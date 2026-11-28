using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Graphics.Gdi;
using Windows.Win32.System.Com;
using Windows.Win32.System.Com.StructuredStorage;
using Windows.Win32.System.Memory;
using Windows.Win32.System.Ole;

namespace Direct2dCad.Windows.Interop;

public sealed unsafe class OleSession : IDisposable
{
    private ILockBytes* _bytes;
    private IStorage* _storage;
    private IOleObject* _object;
    private IOleClientSite* _sitePointer;
    private ClientSite? _site;
    private uint _cookie;
    private bool _viewAdviseAttached, _saving, _disposed;
    private readonly int _thread = Environment.CurrentManagedThreadId;
    public int Aspect { get; }
    /// <summary>The object's name, stored in its payload and given to the server as the object's host name.</summary>
    public string Name { get; set; } = "OLE Object";
    public Action<bool>? Changed { get; set; }
    internal IOleClientSite* CallbackSite => _sitePointer;
    internal ClientSite? Site => _site;
    internal bool HasViewAdvise => _viewAdviseAttached;
    private OleSession(int aspect)
    {
        if (aspect is not (1 or 2 or 4 or 8))
            throw new ArgumentOutOfRangeException(nameof(aspect));
        Aspect = aspect;
    }
    private void CheckAccess()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (Environment.CurrentManagedThreadId != _thread)
            throw new InvalidOperationException("OLE session must stay on its creating apartment thread.");
    }
    private void Attach()
    {
        _site = new(this);
        _sitePointer = NativeComWrappers.Create<IOleClientSite>(_site);
        _object->SetClientSite(_sitePointer).ThrowOnFailure();
        _ = PInvoke.OleSetContainedObject((IUnknown*)_object, true);
        // Static OLE images support storage/drawing but reject advisory host names.
        fixed (char* app = "Direct2dCad", name = "CAD object")
        {
            var hostHr = _object->SetHostNames(new PCWSTR(app), new PCWSTR(name));
            if (hostHr.Failed && hostHr.Value is not (unchecked((int)0x8004000B) or unchecked((int)0x80004001)))
                hostHr.ThrowOnFailure();
        }
        var sink = NativeComWrappers.Query<IAdviseSink>((IUnknown*)_sitePointer);
        try
        {
            fixed (uint* cookie = &_cookie)
            {
                var adviseHr = _object->Advise(sink, cookie);
                if (adviseHr.Failed)
                {
                    if (adviseHr.Value is not (unchecked((int)0x8004000B) or unchecked((int)0x80040003) or unchecked((int)0x80004001)))
                        adviseHr.ThrowOnFailure();
                    _cookie = 0;
                }
            }
            var view = NativeComWrappers.TryQuery<IViewObject>((IUnknown*)_object);
            if (view is not null)
            {
                try
                {
                    _viewAdviseAttached = view->SetAdvise((DVASPECT)Aspect, (uint)ADVF.ADVF_PRIMEFIRST, sink).Succeeded;
                }
                finally { view->Release(); }
            }
        }
        finally { sink->Release(); }
    }
    public static OleSession Load(ReadOnlySpan<byte> storage, int aspect)
    {
        if (storage.Length is <= 0 or > 64 * 1024 * 1024)
            throw new ArgumentOutOfRangeException(nameof(storage));
        var session = new OleSession(aspect);
        var memory = PInvoke.GlobalAlloc(GLOBAL_ALLOC_FLAGS.GMEM_MOVEABLE, (nuint)storage.Length);
        if (memory.IsNull)
            throw new OutOfMemoryException();
        try
        {
            var data = PInvoke.GlobalLock(memory);
            if (data is null)
                throw new OutOfMemoryException();
            try
            {
                storage.CopyTo(new Span<byte>(data, storage.Length));
            }
            finally { PInvoke.GlobalUnlock(memory); }
            fixed (ILockBytes** bytes = &session._bytes)
                PInvoke.CreateILockBytesOnHGlobal(memory, true, bytes).ThrowOnFailure();
            memory = default; // ILockBytes owns the HGLOBAL after successful creation.
            fixed (IStorage** target = &session._storage)
                PInvoke.StgOpenStorageOnILockBytes(session._bytes, null, STGM.STGM_READWRITE | STGM.STGM_SHARE_EXCLUSIVE, null, 0, target).ThrowOnFailure();
            var iid = IOleObject.IID_Guid;
            fixed (IOleObject** target = &session._object)
                PInvoke.OleLoad(session._storage, &iid, null, (void**)target).ThrowOnFailure();
            session.Attach();
            return session;
        }
        catch
        {
            session.Dispose();
            throw;
        }
        finally
        {
            if (!memory.IsNull)
                PInvoke.GlobalFree(memory);
        }
    }
    private void CreateStorage()
    {
        fixed (ILockBytes** bytes = &_bytes)
            PInvoke.CreateILockBytesOnHGlobal(default, true, bytes).ThrowOnFailure();
        fixed (IStorage** storage = &_storage)
            PInvoke.StgCreateDocfileOnILockBytes(_bytes, STGM.STGM_CREATE | STGM.STGM_READWRITE | STGM.STGM_SHARE_EXCLUSIVE, 0, storage).ThrowOnFailure();
    }
    /// <summary>Embeds a file through its registered OLE server (or as a package), as Insert Object does.</summary>
    public static OleSession FromFile(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (!File.Exists(path))
            throw new FileNotFoundException("The OLE source file does not exist.", path);
        var session = new OleSession(1) { Name = Path.GetFileName(path) };
        try
        {
            session.CreateStorage();
            var clsid = Guid.Empty;
            var iid = IOleObject.IID_Guid;
            fixed (char* file = path)
            fixed (IOleObject** target = &session._object)
                PInvoke.OleCreateFromFile(&clsid, new PCWSTR(file), &iid, OLERENDER.OLERENDER_DRAW, null, null, session._storage, (void**)target)
                    .ThrowOnFailure();
            session.Attach();
            return session;
        }
        catch
        {
            session.Dispose();
            throw;
        }
    }
    public static OleSession? FromClipboard()
    {
        IDataObject* data = null;
        PInvoke.OleGetClipboard(&data).ThrowOnFailure();
        try
        {
            if (PInvoke.OleQueryCreateFromData(data).Value != 0)
                return null;
            var session = new OleSession(1);
            try
            {
                session.CreateStorage();
                var iid = IOleObject.IID_Guid;
                fixed (IOleObject** target = &session._object)
                    PInvoke.OleCreateFromData(data, &iid, OLERENDER.OLERENDER_DRAW, null, null, session._storage, (void**)target).ThrowOnFailure();
                session.Attach();
                return session;
            }
            catch
            {
                session.Dispose();
                throw;
            }
        }
        finally { data->Release(); }
    }
#if SMOKE_TESTS
    public static OleSession CreateFixture()
    {
        var session = new OleSession(1);
        var data = NativeComWrappers.Create<IDataObject>(new OleFixtureData());
        try
        {
            session.CreateStorage();
            var iid = IOleObject.IID_Guid;
            var format = OleFixtureData.Format;
            fixed (IOleObject** target = &session._object)
            {
                PInvoke.OleCreateStaticFromData(
                    data, &iid, OLERENDER.OLERENDER_FORMAT, &format, null, session._storage, (void**)target).ThrowOnFailure();
            }
            session.Attach();
            return session;
        }
        catch
        {
            session.Dispose();
            throw;
        }
        finally { data->Release(); }
    }
#endif
    private void Save()
    {
        CheckAccess();
        if (_saving)
            return;
        _saving = true;
        IPersistStorage* persist = null;
        try
        {
            persist = NativeComWrappers.Query<IPersistStorage>((IUnknown*)_object);
            PInvoke.OleSave(persist, _storage, true).ThrowOnFailure();
            persist->SaveCompleted(null);
            _storage->Commit(0);
        }
        finally
        {
            if (persist is not null)
                persist->Release();
            _saving = false;
        }
    }
    public (byte[] Storage, double AspectRatio) Snapshot()
    {
        Save();
        STATSTG stat = default;
        _bytes->Stat(&stat, 1);
        if (stat.cbSize is 0 or > 64 * 1024 * 1024)
            throw new InvalidDataException("OLE storage exceeds its size budget.");
        var result = new byte[(int)stat.cbSize];
        uint read = 0;
        fixed (byte* data = result)
            _bytes->ReadAt(0, data, (uint)result.Length, &read);
        if (read != result.Length)
            throw new EndOfStreamException();
        SIZE extent = default;
        if (_object->GetExtent((DVASPECT)Aspect, &extent).Failed)
            extent = default;
        return (result, ResolveAspectRatio(extent.cx, extent.cy));
    }
    /// <summary>Width over height of an object's extent; 4:3 when the server reports no usable extent.</summary>
    public static double ResolveAspectRatio(int width, int height) => width > 0 && height > 0 ? Math.Clamp(width / (double)height, 1e-6, 1e6) : 4.0 / 3.0;
    /// <summary>The object's current storage in the D2CAD-OLE1 envelope, with its name and aspect ratio.</summary>
    public OleSnapshot CreateSnapshot()
    {
        var (storage, aspect) = Snapshot();
        var name = string.IsNullOrWhiteSpace(Name) ? "OLE Object" : Name;
        return new(new OlePayload(storage, Aspect, name).Encode(), name, aspect);
    }
    public void BeginEdit(nint owner)
    {
        CheckAccess();
        PInvoke.OleRun((IUnknown*)_object).ThrowOnFailure();
        // The server titles its editor with the object's name.
        fixed (char* app = "Direct2dCad", name = Name)
        {
            var hostHr = _object->SetHostNames(new PCWSTR(app), new PCWSTR(name));
            if (hostHr.Failed && hostHr.Value is not (unchecked((int)0x8004000B) or unchecked((int)0x80004001)))
                hostHr.ThrowOnFailure();
        }
        InvokeEditVerb(verb =>
        {
            RECT rect = new(0, 0, 800, 600);
            return _object->DoVerb(verb, null, _sitePointer, 0, new HWND(owner), &rect).Value;
        });
    }
    public const int OleIverbPrimary = 0, OleIverbShow = -1, OleIverbOpen = -2;
    private const int OleObjSInvalidVerb = 0x00040180, OleObjSCannotDoVerbNow = 0x00040181;
    /// <summary>Tries OPEN, then PRIMARY, then SHOW, as the WPF host does, and returns the verb that ran.
    /// DoVerb reports an unsupported verb as a success code, so those codes fall through as well.</summary>
    public static int InvokeEditVerb(Func<int, int> doVerb)
    {
        ArgumentNullException.ThrowIfNull(doVerb);
        var failure = 0;
        foreach (var verb in (ReadOnlySpan<int>)[OleIverbOpen, OleIverbPrimary, OleIverbShow])
        {
            var result = doVerb(verb);
            if (result >= 0 && result is not (OleObjSInvalidVerb or OleObjSCannotDoVerbNow))
                return verb;
            failure = result;
        }
        throw new InvalidOperationException(
            $"The OLE object could not be opened for editing: it supports none of the open, primary or show verbs (0x{failure:X8}).");
    }
    public byte[] Draw(int fullWidth, int fullHeight, int x, int y, int width, int height)
    {
        CheckAccess();
        if (width <= 0
            || height <= 0
            || fullWidth < width
            || fullHeight < height
            || x < 0
            || y < 0
            || x > fullWidth - width
            || y > fullHeight - height
            || (long)width * height > 16 * 1024 * 1024)
            throw new ArgumentOutOfRangeException(nameof(width));
        var dc = PInvoke.CreateCompatibleDC(default);
        if (dc.IsNull)
            throw new System.ComponentModel.Win32Exception();
        HBITMAP bitmap = default;
        HGDIOBJ old = default;
        try
        {
            BITMAPINFO info = default;
            info.bmiHeader.biSize = (uint)sizeof(BITMAPINFOHEADER);
            info.bmiHeader.biWidth = width;
            info.bmiHeader.biHeight = -height;
            info.bmiHeader.biPlanes = 1;
            info.bmiHeader.biBitCount = 32;
            void* pixels = null;
            bitmap = PInvoke.CreateDIBSection(dc, &info, DIB_USAGE.DIB_RGB_COLORS, &pixels, default, 0);
            if (bitmap.IsNull || pixels is null)
                throw new System.ComponentModel.Win32Exception();
            old = PInvoke.SelectObject(dc, bitmap);
            var count = checked(width * height * 4);
            new Span<byte>(pixels, count).Fill(255);
            RECT rect = new(-x, -y, fullWidth - x, fullHeight - y);
            PInvoke.OleDraw((IUnknown*)_object, (uint)Aspect, dc, &rect).ThrowOnFailure();
            var result = new byte[count];
            new ReadOnlySpan<byte>(pixels, count).CopyTo(result);
            for (var i = 3; i < count; i += 4)
                result[i] = 255;
            return result;
        }
        finally
        {
            if (!old.IsNull)
                PInvoke.SelectObject(dc, old);
            if (!bitmap.IsNull)
                PInvoke.DeleteObject(bitmap);
            PInvoke.DeleteDC(dc);
        }
    }
    private void Notify(bool persisted)
    {
        if (!_disposed && !_saving)
            Changed?.Invoke(persisted);
    }
    public void Dispose()
    {
        if (_disposed)
            return;
        CheckAccess();
        _disposed = true;
        Changed = null;
        if (_site is not null)
            _site._session = null;
        try
        {
            if (_object is not null)
            {
                try
                {
                    _ = _object->Close(1);
                    if (_viewAdviseAttached)
                    {
                        var view = NativeComWrappers.TryQuery<IViewObject>((IUnknown*)_object);
                        if (view is not null)
                        {
                            try { _ = view->SetAdvise((DVASPECT)Aspect, 0, null); }
                            finally { view->Release(); }
                        }
                        _viewAdviseAttached = false;
                    }
                    if (_cookie != 0)
                    {
                        _ = _object->Unadvise(_cookie);
                        _cookie = 0;
                    }
                    _ = _object->SetClientSite(null);
                }
                finally
                {
                    _object->Release();
                    _object = null;
                }
            }
        }
        finally
        {
            try
            {
                if (_sitePointer is not null)
                {
                    _sitePointer->Release();
                    _sitePointer = null;
                }
            }
            finally
            {
                try
                {
                    if (_storage is not null)
                    {
                        _storage->Release();
                        _storage = null;
                    }
                }
                finally
                {
                    if (_bytes is not null)
                    {
                        _bytes->Release();
                        _bytes = null;
                    }
                }
            }
        }
    }
    internal sealed class ClientSite(OleSession session) : IOleClientSite.Interface, IAdviseSink.Interface
    {
        internal OleSession? _session = session;
        public HRESULT SaveObject()
        {
            if (_session is null)
                return (HRESULT)unchecked((int)0x8000FFFF);
            _session.Save();
            _session.Notify(true);
            return (HRESULT)0;
        }
        public HRESULT GetMoniker(uint assign, uint which, IMoniker** result)
        {
            if (result is not null)
                *result = null;
            return (HRESULT)unchecked((int)0x80004001);
        }
        public HRESULT GetContainer(IOleContainer** result)
        {
            if (result is not null)
                *result = null;
            return (HRESULT)unchecked((int)0x80004002);
        }
        public HRESULT ShowObject() => (HRESULT)0;
        // A server hiding its window has finished editing, as the WPF host has always treated it.
        public HRESULT OnShowWindow(BOOL show)
        {
            if (!show)
                _session?.Notify(true);
            return (HRESULT)0;
        }
        public HRESULT RequestNewObjectLayout() => (HRESULT)unchecked((int)0x80004001);
        // void-returning COM callbacks must never let a managed exception escape the thunk (CsWin32 calls Environment.FailFast).
        private void NotifyFromVoidCallback(bool persisted)
        {
            try { _session?.Notify(persisted); }
            catch (Exception ex) when (ex is not OutOfMemoryException) { }
        }
        public void OnDataChange(FORMATETC* format, STGMEDIUM* medium) => NotifyFromVoidCallback(false);
        public void OnViewChange(uint aspect, int index) => NotifyFromVoidCallback(false);
        public void OnRename(IMoniker* moniker) { }
        public void OnSave() => NotifyFromVoidCallback(true);
        public void OnClose() => NotifyFromVoidCallback(true);
    }
}
