namespace Direct2dCad.ViewModels.Tools;

public interface IActiveEditorContext
{
    EditorTabViewModel? Current { get; }

    void SetCurrent(EditorTabViewModel? editorTab);
}

internal sealed class ActiveEditorContext : IActiveEditorContext
{
    private EditorTabViewModel? _current;
    private MainViewModel? _host;

    public EditorTabViewModel? Current => Volatile.Read(ref _current);

    internal MainViewModel? Host => Volatile.Read(ref _host);

    public void SetCurrent(EditorTabViewModel? editorTab) =>
        Volatile.Write(ref _current, editorTab);

    internal void AttachHost(MainViewModel host) =>
        Volatile.Write(ref _host, host);

    internal void DetachHost(MainViewModel host) =>
        Interlocked.CompareExchange(ref _host, null, host);
}
