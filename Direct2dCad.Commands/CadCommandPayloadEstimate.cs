using System.Collections;
using System.Collections.Concurrent;
using System.Reflection;
using Direct2dCad.Db.Cad;
namespace Direct2dCad.Commands;

/// <summary>Conservative retained managed payload estimate, not process RSS. No native resource inspection.</summary>
/// <remarks>
/// Large arrays of references (entity copies, clipboard items, nested commands) are sized from a
/// sample of their elements, so the cost stays flat for commands that touch a million entities.
/// </remarks>
public static class CadCommandPayloadEstimate
{
    private const int ReferenceSize = 8;
    private const int ObjectHeaderSize = 32;
    private const int ArrayHeaderSize = 24;
    // Arrays with more elements than this are sized from SampleSize evenly spaced elements.
    internal const int SampleThreshold = 4096;
    private const int SampleSize = 1024;
    // Guards against pathological graphs (for example a very long linked list) that sampling cannot shorten.
    private const int MaximumVisits = 1_000_000;

    private static readonly ConcurrentDictionary<Type, TypeLayout> Layouts = new();
    private static readonly ConcurrentDictionary<Type, int> UnmanagedSizes = new();

    public static long Estimate(ICadCommand command) => Estimate((object)command);

    /// <summary>Also supports editor commands without a dependency on the editor assembly.</summary>
    public static long Estimate(object command)
    {
        ArgumentNullException.ThrowIfNull(command);
        return Math.Max(256, new Walker().Walk(command));
    }

    private sealed class Walker
    {
        private readonly HashSet<object> _seen = new(ReferenceEqualityComparer.Instance);
        private int _visits;

        public long Walk(object root)
        {
            var pending = new Stack<object>();
            pending.Push(root);
            return Drain(pending);
        }

        private long Drain(Stack<object> pending)
        {
            long bytes = 0;
            while (pending.TryPop(out var value))
            {
                if (!value.GetType().IsValueType && !_seen.Add(value)) continue;
                bytes += Visit(value, pending);
            }
            return bytes;
        }

        // The object's own bytes; whatever it references is pushed to pending.
        private long Visit(object value, Stack<object> pending)
        {
            var type = value.GetType();
            if (value is string text) return 24 + text.Length * 2L;
            if (value is CadDocument || value is Delegate) return 64;
            if (value is Array array) return ArrayBytes(array, type.GetElementType()!, pending);

            var unmanagedSize = GetUnmanagedSize(type);
            if (unmanagedSize > 0) return unmanagedSize;

            var layout = Layouts.GetOrAdd(type, CreateLayout);
            // A struct is stored inline in its array or owner, which counted no reference for it.
            var bytes = (type.IsValueType ? 0 : ObjectHeaderSize) + layout.InlineBytes;
            if (!layout.Traverse || ++_visits > MaximumVisits) return bytes;
            foreach (var field in layout.TraversedFields)
                if (field.GetValue(value) is { } item) pending.Push(item);
            return bytes;
        }

        private long ArrayBytes(Array array, Type element, Stack<object> pending)
        {
            // Arrays of reference-free elements (primitives, enums, CadPointD, EntityId, ...) are sized in
            // one step; walking them element by element boxed every item and dominated command execution.
            var elementSize = GetUnmanagedSize(element);
            if (elementSize > 0) return ArrayHeaderSize + array.LongLength * elementSize;
            var bytes = ArrayHeaderSize + array.LongLength * (element.IsValueType ? 0 : ReferenceSize);
            if (array.Length <= SampleThreshold || array.Rank != 1)
            {
                foreach (var item in array)
                    if (item is not null) pending.Push(item);
                return bytes;
            }
            return bytes + SampleElements(array, element.IsValueType);
        }

        /// <summary>
        /// Walks evenly spaced elements in two interleaved halves and extrapolates from the second:
        /// anything the elements share (layers, styles, the document) is counted in the first half,
        /// so it is counted once instead of being multiplied by the element count.
        /// </summary>
        private long SampleElements(Array array, bool valueElements)
        {
            // Mark every element as seen first, so another collection of the same objects adds nothing.
            var references = array as object?[];
            object? Element(int index) => references is null ? array.GetValue(index) : references[index];
            var fresh = new BitArray(array.Length);
            var freshCount = 0;
            for (var index = 0; index < array.Length; index++)
                if (Element(index) is { } item && (valueElements || _seen.Add(item)))
                {
                    fresh[index] = true;
                    freshCount++;
                }
            if (freshCount == 0) return 0;

            long firstBytes = 0, secondBytes = 0;
            int firstCount = 0, secondCount = 0;
            for (var half = 0; half < 2; half++)
                for (var sample = half; sample < SampleSize; sample += 2)
                {
                    var index = (int)((sample + 0.5) * array.Length / SampleSize);
                    if (!fresh[index]) continue;
                    var pending = new Stack<object>();
                    var bytes = Visit(Element(index)!, pending) + Drain(pending);
                    if (half == 0) { firstBytes += bytes; firstCount++; }
                    else { secondBytes += bytes; secondCount++; }
                }
            var remaining = freshCount - firstCount - secondCount;
            var perElement = secondCount > 0 ? (double)secondBytes / secondCount : firstCount > 0 ? (double)firstBytes / firstCount : 0;
            return firstBytes + secondBytes + (long)(remaining * perElement);
        }
    }

    /// <summary>Bytes of a type that holds no managed references, or 0 when it is (or contains) a reference.</summary>
    /// <remarks>Reflection over fields only, so it stays NativeAOT-safe (no MakeGenericMethod). Padding is ignored.</remarks>
    private static int GetUnmanagedSize(Type type) => UnmanagedSizes.GetOrAdd(type, ComputeUnmanagedSize);

    private static int ComputeUnmanagedSize(Type type)
    {
        if (type.IsEnum) return GetUnmanagedSize(Enum.GetUnderlyingType(type));
        if (type.IsPointer || type == typeof(nint) || type == typeof(nuint)) return IntPtr.Size;
        if (type.IsPrimitive)
            return Type.GetTypeCode(type) switch
            {
                TypeCode.Boolean or TypeCode.Byte or TypeCode.SByte => 1,
                TypeCode.Char or TypeCode.Int16 or TypeCode.UInt16 => 2,
                TypeCode.Int32 or TypeCode.UInt32 or TypeCode.Single => 4,
                _ => 8,
            };
        if (!type.IsValueType) return 0;
        var size = 0;
        foreach (var field in GetInstanceFields(type))
        {
            var fieldSize = GetUnmanagedSize(field.FieldType);
            if (fieldSize == 0) return 0;
            size += fieldSize;
        }
        return Math.Max(1, size);
    }

    private static TypeLayout CreateLayout(Type type)
    {
        long inline = 0;
        var traversed = new List<FieldInfo>();
        foreach (var field in GetInstanceFields(type))
        {
            var size = GetUnmanagedSize(field.FieldType);
            if (size > 0) inline += size;
            else
            {
                if (!field.FieldType.IsValueType) inline += ReferenceSize;
                traversed.Add(field);
            }
        }
        // Outside our assemblies only collections are followed; other framework objects count as their own size.
        var traverse = type.Assembly == typeof(ICadCommand).Assembly || type.Assembly.GetName().Name!.StartsWith("Direct2dCad") ||
            type.Namespace?.StartsWith("System.Collections") != false;
        return new TypeLayout(inline, traversed.ToArray(), traverse);
    }

    private static FieldInfo[] GetInstanceFields(Type type)
    {
        // Selection commands retain their old selection in a private base field.
        // GetFields on the derived type alone does not include that payload.
        var fields = new List<FieldInfo>();
        for (var current = type; current is not null; current = current.BaseType)
            fields.AddRange(current.GetFields(BindingFlags.Instance | BindingFlags.Public |
                BindingFlags.NonPublic | BindingFlags.DeclaredOnly));
        return fields.ToArray();
    }

    private sealed record TypeLayout(long InlineBytes, FieldInfo[] TraversedFields, bool Traverse);
}
