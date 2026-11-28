using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;

namespace Direct2dCad.Db.Tests;

/// <summary>
/// Entities change only through commands (or IO and command code that sees Db internals), so that every
/// change is undoable. Reflection over the built Db assembly fails here when a mutator becomes reachable
/// from other assemblies again: a public, non-init settable property, or a public method named Set*,
/// Restore*, Erase* or *Internal on an entity type, a style interface, the entity style extensions or
/// the document's entity API. Adding an allow-list entry is a decision and needs a reason.
/// </summary>
public sealed partial class EntityEncapsulationReviewTests
{
    private static readonly Dictionary<string, string> Allowed = new(StringComparer.Ordinal)
    {
        ["CadText.SetLocalBounds"] =
            "Derived DirectWrite measurement cache, not document state: the editor applies measured bounds " +
            "outside the history on purpose (CadEditor.ApplyDerivedTextBounds), and rendering copies it to " +
            "its local geometry.",
    };

    [GeneratedRegex("^(Set|Restore|Erase)([A-Z_]|$)|Internal$")]
    private static partial Regex MutatorName();

    [Fact]
    public void EntityTypesAndTheDocumentEntityApi_ExposeNoPublicMutators()
    {
        var violations = FindViolations(typeof(CadEntity).Assembly).ToList();

        Assert.True(violations.Count == 0,
            "Entity mutators must stay internal (route the change through a command):" +
            Environment.NewLine + string.Join(Environment.NewLine, violations));
    }

    [Fact]
    public void EveryAllowListEntryStillNamesAPublicMember()
    {
        var reachable = ScannedTypes(typeof(CadEntity).Assembly)
            .SelectMany(type => type.GetMembers(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly)
                .Select(member => $"{type.Name}.{member.Name}"))
            .ToHashSet(StringComparer.Ordinal);

        Assert.All(Allowed, entry =>
        {
            Assert.Contains(entry.Key, reachable);
            Assert.False(string.IsNullOrWhiteSpace(entry.Value));
        });
    }

    [Fact]
    public void Scanner_FlagsPublicSettersAndMutatorMethods_ButNotInitOrReadOnlyMembers()
    {
        var found = FindViolations(typeof(LeakyProbe)).ToList();

        Assert.Equal(
            [
                "LeakyProbe.EraseAll()",
                "LeakyProbe.ProtectedInternalSetter (settable property)",
                "LeakyProbe.RestoreState()",
                "LeakyProbe.SetValue()",
                "LeakyProbe.Settable (settable property)",
                "LeakyProbe.StoreInternal()",
            ],
            found.Order(StringComparer.Ordinal));
    }

    private static IEnumerable<Type> ScannedTypes(Assembly assembly) =>
        assembly.GetTypes().Where(type =>
            typeof(CadEntity).IsAssignableFrom(type) ||
            type == typeof(ICadGraphicStyledEntity) ||
            type == typeof(ICadFillStyledEntity) ||
            type == typeof(CadEntityStyles) ||
            type == typeof(CadDocument));

    private static IEnumerable<string> FindViolations(Assembly assembly) =>
        ScannedTypes(assembly).SelectMany(type => FindViolations(type, documentEntityApiOnly: type == typeof(CadDocument)));

    private static IEnumerable<string> FindViolations(Type type, bool documentEntityApiOnly = false)
    {
        const BindingFlags Flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance |
                                   BindingFlags.Static | BindingFlags.DeclaredOnly;

        if (!documentEntityApiOnly)
        {
            foreach (var property in type.GetProperties(Flags))
            {
                if (property.SetMethod is { } setter && IsReachable(setter) && !IsInitOnly(setter) &&
                    !Allowed.ContainsKey($"{type.Name}.{property.Name}"))
                    yield return $"{type.Name}.{property.Name} (settable property)";
            }

            foreach (var field in type.GetFields(Flags))
            {
                if ((field.IsPublic || field.IsFamilyOrAssembly) && !field.IsInitOnly && !field.IsLiteral)
                    yield return $"{type.Name}.{field.Name} (writable field)";
            }
        }

        foreach (var method in type.GetMethods(Flags))
        {
            if (method.IsSpecialName || !IsReachable(method) || !MutatorName().IsMatch(method.Name))
                continue;
            if (documentEntityApiOnly && !TouchesEntities(method))
                continue;
            if (!Allowed.ContainsKey($"{type.Name}.{method.Name}"))
                yield return $"{type.Name}.{method.Name}()";
        }
    }

    // Reachable from another assembly: public, or protected internal (any subclass may call it).
    private static bool IsReachable(MethodBase method) => method.IsPublic || method.IsFamilyOrAssembly;

    private static bool IsInitOnly(MethodInfo setter) =>
        setter.ReturnParameter.GetRequiredCustomModifiers().Contains(typeof(IsExternalInit));

    // The document's entity API: members that take or return entities, entity ids or detached entity sets.
    private static bool TouchesEntities(MethodInfo method) =>
        method.GetParameters().Select(parameter => parameter.ParameterType).Append(method.ReturnType).Any(IsEntityType);

    private static bool IsEntityType(Type type) =>
        typeof(CadEntity).IsAssignableFrom(type) ||
        type == typeof(EntityId) ||
        type == typeof(CadDetachedBlockDefinition) ||
        (type.IsGenericType && type.GetGenericArguments().Any(IsEntityType)) ||
        (type.IsArray && IsEntityType(type.GetElementType()!));

    private class LeakyProbe
    {
        public int Settable { get; set; }
        public int InitOnly { get; init; }
        public int ReadOnly { get; private set; }
        protected internal int ProtectedInternalSetter { get; set; }
        internal int InternalSetter { get; set; }
        public void SetValue() => ReadOnly = InternalSetter;
        public void RestoreState() { }
        public void EraseAll() { }
        public void StoreInternal() { }
        public void Settle() { }
        public bool TryGetSettings() => InitOnly == 0;
        internal void SetHidden() { }
    }
}
