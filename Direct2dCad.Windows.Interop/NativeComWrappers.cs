using System.Collections;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Windows.Win32;
using Windows.Win32.Storage.Xps;
using Windows.Win32.Storage.Xps.Printing;
using Windows.Win32.System.Com;
using Windows.Win32.System.Ole;

namespace Direct2dCad.Windows.Interop;

// CsWin32 supplies every ABI signature and callback thunk. ComWrappers supplies
// the runtime's AOT-compatible identity, QueryInterface and reference counting.
internal sealed unsafe class NativeComWrappers : ComWrappers
{
    internal static NativeComWrappers Instance { get; } = new();
    private static readonly ComInterfaceEntry* SiteEntries = Allocate(Entry<IOleClientSite>(), Entry<IAdviseSink>());
#if SMOKE_TESTS
    private static readonly ComInterfaceEntry* DataEntries = Allocate(Entry<IDataObject>());
#endif
    private static readonly ComInterfaceEntry* PrintEntries = CreatePrintEntries();
    private static ComInterfaceEntry* CreatePrintEntries() =>
        OperatingSystem.IsWindowsVersionAtLeast(10) ? Allocate(Entry<IPrintDocumentPackageTarget>(), Entry<IXpsDocumentPackageTarget>()) : null;
    // The status event derives from IDispatch; a connection point may ask the sink for either.
    private static readonly ComInterfaceEntry* PrintStatusEntries = CreatePrintStatusEntries();
    private static ComInterfaceEntry* CreatePrintStatusEntries()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(8))
            return null;
        var vtable = PrintJobStatusSink.CreateVTable();
        return Allocate(
            new ComInterfaceEntry { IID = IPrintDocumentPackageStatusEvent.IID_Guid, Vtable = vtable },
            new ComInterfaceEntry { IID = IDispatch.IID_Guid, Vtable = vtable });
    }
    private static ComInterfaceEntry Entry<T>() where T : unmanaged, IComIID, IVTable => new() { IID = T.Guid, Vtable = (nint)T.VTable };
    private static ComInterfaceEntry* Allocate(params ComInterfaceEntry[] entries)
    {
        var memory = (ComInterfaceEntry*)RuntimeHelpers.AllocateTypeAssociatedMemory(typeof(NativeComWrappers), sizeof(ComInterfaceEntry) * entries.Length);
        entries.CopyTo(new Span<ComInterfaceEntry>(memory, entries.Length)); return memory;
    }
    protected override ComInterfaceEntry* ComputeVtables(object obj, CreateComInterfaceFlags flags, out int count)
    {
        if (obj is OleSession.ClientSite) { count = 2; return SiteEntries; }
#if SMOKE_TESTS
        if (obj is OleFixtureData) { count = 1; return DataEntries; }
#endif
        if (obj is XpsFileTarget) { count = 2; return PrintEntries; }
        if (obj is PrintJobStatusSink) { count = 2; return PrintStatusEntries; }
        throw new NotSupportedException("Unsupported COM callback object.");
    }
    protected override object CreateObject(nint externalComObject, CreateObjectFlags flags) =>
        throw new NotSupportedException("Native objects use CsWin32's typed pointers.");
    protected override void ReleaseObjects(IEnumerable objects) => throw new NotSupportedException();
    internal static void PopulateIUnknown(IUnknown.Vtbl* vtable)
    {
        GetIUnknownImpl(out var query, out var addRef, out var release);
        var slots = (nint*)vtable; slots[0] = query; slots[1] = addRef; slots[2] = release;
    }
    internal static T* Create<T>(object obj) where T : unmanaged, IComIID
    {
        var unknown = (IUnknown*)Instance.GetOrCreateComInterfaceForObject(obj, CreateComInterfaceFlags.None);
        try { return Query<T>(unknown); } finally { unknown->Release(); }
    }
    internal static T* Query<T>(IUnknown* source) where T : unmanaged, IComIID
    {
        var iid = T.Guid; void* result = null; source->QueryInterface(&iid, &result).ThrowOnFailure(); return (T*)result;
    }
    internal static T* TryQuery<T>(IUnknown* source) where T : unmanaged, IComIID
    {
        var iid = T.Guid;
        void* result = null;
        return source->QueryInterface(&iid, &result).Succeeded ? (T*)result : null;
    }
}
