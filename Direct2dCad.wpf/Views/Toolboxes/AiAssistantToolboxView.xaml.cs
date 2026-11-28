using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Direct2dCad.ViewModels.Toolboxes;
using Direct2dCad.wpf.Services.Input;

namespace Direct2dCad.wpf.Views.Toolboxes;

public partial class AiAssistantToolboxView : UserControl
{
    private INotifyCollectionChanged? _messages;
    private AiChatItemViewModel? _followedMessage;
    private bool _scrollPending;
    private bool _followPending;

    public AiAssistantToolboxView()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        DataContextChanged += OnDataContextChanged;
        Unloaded += OnUnloaded;
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        DetachMessages();
        AttachMessages(e.NewValue as AiAssistantToolboxViewModel);
    }

    private void OnLoaded(object sender, RoutedEventArgs e) =>
        AttachMessages(DataContext as AiAssistantToolboxViewModel);

    private void OnMessagesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        FollowLastMessage();
        if (_scrollPending)
            return;

        _scrollPending = true;
        Dispatcher.BeginInvoke(new Action(() =>
        {
            try
            {
                if (IsLoaded && MessagesList.Items.Count > 0)
                    MessagesList.ScrollIntoView(MessagesList.Items[^1]);
            }
            finally
            {
                _scrollPending = false;
            }
        }), DispatcherPriority.Background);
    }

    // A streamed reply grows in place; keep its newest line in view while the reader is at the bottom.
    private void FollowLastMessage()
    {
        var last = MessagesList.Items.Count > 0 ? MessagesList.Items[^1] as AiChatItemViewModel : null;
        if (ReferenceEquals(last, _followedMessage))
            return;
        if (_followedMessage is not null)
            _followedMessage.PropertyChanged -= OnFollowedMessageChanged;
        _followedMessage = last;
        if (_followedMessage is not null)
            _followedMessage.PropertyChanged += OnFollowedMessageChanged;
    }

    private void OnFollowedMessageChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(AiChatItemViewModel.Content) || _followPending ||
            FindScrollViewer(MessagesList) is not { } scrollViewer ||
            scrollViewer.VerticalOffset < scrollViewer.ScrollableHeight - 24)
        {
            return;
        }

        _followPending = true;
        Dispatcher.BeginInvoke(new Action(() =>
        {
            _followPending = false;
            if (IsLoaded)
                scrollViewer.ScrollToEnd();
        }), DispatcherPriority.Background);
    }

    private static ScrollViewer? FindScrollViewer(DependencyObject root)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is ScrollViewer scrollViewer)
                return scrollViewer;
            if (FindScrollViewer(child) is { } nested)
                return nested;
        }
        return null;
    }

    private void OnPromptPreviewKeyDown(object sender, KeyEventArgs e)
        => HandlePromptKey(e.Key, Keyboard.Modifiers, e);

    internal void HandlePromptKey(Key key, ModifierKeys modifiers, KeyEventArgs e)
        => HandlePromptKey(DataContext as AiAssistantToolboxViewModel, key, modifiers, e);

    internal static void HandlePromptKey(AiAssistantToolboxViewModel? viewModel,
        Key key, ModifierKeys modifiers, KeyEventArgs e)
    {
        // IME confirmation belongs to the text editor; never reinterpret ImeProcessedKey as Enter.
        if (e.Handled || key is Key.ImeProcessed or Key.DeadCharProcessed) return;

        if (CadShortcutCatalog.Find(CadShortcutScope.AiPrompt, key, modifiers) is not { } shortcut)
            return;
        // A disabled send still owns Enter, so it cannot confirm a drawing underneath (see the view model).
        if (viewModel is null)
        {
            e.Handled = shortcut.Action == CadShortcutAction.SendPrompt;
            return;
        }

        var isRepeat = shortcut.Action == CadShortcutAction.SendPrompt
            ? CadEnterKeyGuard.ShouldIgnoreRepeat(e, modifiers) : e.IsRepeat;
        if (viewModel.HandlePromptShortcut(shortcut.Action, isRepeat, ClipboardHasAttachment))
            e.Handled = true;
    }

    private static bool ClipboardHasAttachment() =>
        Clipboard.ContainsImage() ||
        Clipboard.ContainsFileDropList() && Clipboard.GetFileDropList().Cast<string>().Any(file => !string.IsNullOrWhiteSpace(file));

    private void OnUnloaded(object sender, RoutedEventArgs e) => DetachMessages();

    private void AttachMessages(AiAssistantToolboxViewModel? viewModel)
    {
        if (viewModel is null || ReferenceEquals(_messages, viewModel.Messages))
            return;

        DetachMessages();
        _messages = viewModel.Messages;
        _messages.CollectionChanged += OnMessagesChanged;
        FollowLastMessage();
    }

    private void DetachMessages()
    {
        if (_messages is not null)
            _messages.CollectionChanged -= OnMessagesChanged;
        _messages = null;
        if (_followedMessage is not null)
            _followedMessage.PropertyChanged -= OnFollowedMessageChanged;
        _followedMessage = null;
    }
}
