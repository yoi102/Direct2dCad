using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using Direct2dCad.ViewModels.Toolboxes;

namespace Direct2dCad.wpf.Views.Toolboxes;
/// <summary>
/// Interaction logic for EntityPropertiesToolboxView.xaml
/// </summary>
public partial class EntityPropertiesToolboxView : UserControl
{
    private readonly Dictionary<Type, FrameworkElement> _pooledViews = [];
    private EntityPropertiesToolboxViewModel? _viewModel;
    private FrameworkElement? _activeView;

    /// <summary>Called with each property view as it is built, before it is mounted and bound.</summary>
    internal Action<FrameworkElement>? PropertyViewCreated { get; set; }

    public EntityPropertiesToolboxView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        Loaded += (_, _) => SyncEntityView();
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_viewModel is not null)
            _viewModel.PropertyChanged -= OnViewModelPropertyChanged;

        _viewModel = e.NewValue as EntityPropertiesToolboxViewModel;
        if (_viewModel is not null)
        {
            _viewModel.PropertyChanged += OnViewModelPropertyChanged;
            ClearPooledDataContexts();
            SyncEntityView();
        }
        else
        {
            ClearPooledDataContexts();
        }
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is null)
        {
            ClearPooledDataContexts();
            SyncEntityView();
            return;
        }

        // The toolbox reports the new document before it replaces Entity, which then still is a panel of the
        // document being left. Binding it again here kept that document alive in a hidden view after it closed;
        // the Entity change that follows shows the new document's panel.
        if (e.PropertyName == nameof(EntityPropertiesToolboxViewModel.DocumentViewModel))
        {
            ClearPooledDataContexts();
            return;
        }

        if (e.PropertyName == nameof(EntityPropertiesToolboxViewModel.Entity))
            SyncEntityView();
    }

    // Reusing one mounted view per entity property ViewModel type avoids tearing down and
    // rebuilding MahApps/MaterialDesign control templates on every selection change (~250-380 ms -> ~2 ms).
    private void SyncEntityView()
    {
        var entity = _viewModel?.Entity;
        if (entity is null)
        {
            HideActiveView();
            return;
        }

        var type = entity.GetType();
        if (!_pooledViews.TryGetValue(type, out var view))
        {
            view = CreateViewFor(entity, type);
            PropertyViewCreated?.Invoke(view);
            view.Visibility = Visibility.Collapsed;
            EntityPropertyHost.Children.Add(view);
            _pooledViews[type] = view;
        }

        if (!ReferenceEquals(_activeView, view))
        {
            HideActiveView();
            _activeView = view;
        }

        if (view is ContentPresenter presenter)
            presenter.Content = entity;
        if (!ReferenceEquals(view.DataContext, entity))
            view.DataContext = entity;
        view.Visibility = Visibility.Visible;
    }

    private void HideActiveView()
    {
        if (_activeView is null)
            return;

        _activeView.Visibility = Visibility.Collapsed;
        _activeView = null;
    }

    private void ClearPooledDataContexts()
    {
        HideActiveView();
        foreach (var view in _pooledViews.Values)
        {
            if (view is ContentPresenter presenter)
                presenter.Content = null;
            view.DataContext = null;
        }
    }

    private FrameworkElement CreateViewFor(object entity, Type type)
    {
        for (var current = type; current is not null && current != typeof(object); current = current.BaseType)
        {
            // DataTemplates live in the child Grid.Resources, so resolve upward from EntityPropertyHost.
            if (EntityPropertyHost.TryFindResource(new DataTemplateKey(current)) is DataTemplate template &&
                template.LoadContent() is FrameworkElement element)
            {
                return element;
            }
        }

        return new ContentPresenter { Content = entity };
    }

    private void PropertiesScrollViewer_OnPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (sender is not ScrollViewer outer || outer.ScrollableHeight <= 0)
            return;

        for (var source = e.OriginalSource as DependencyObject; source is not null;
             source = source is Visual or Visual3D ? VisualTreeHelper.GetParent(source) : LogicalTreeHelper.GetParent(source))
        {
            if (source is not ScrollViewer inner)
                continue;

            // Inline editors may expose a non-scrollable inner viewer. Pass their
            // wheel input to the shared property viewer in that case.
            if (!ReferenceEquals(inner, outer) && inner.ScrollableHeight <= 0)
            {
                var distance = SystemParameters.WheelScrollLines < 0
                    ? outer.ViewportHeight
                    : SystemParameters.WheelScrollLines * 16;
                outer.ScrollToVerticalOffset(outer.VerticalOffset - e.Delta / 120d * distance);
                e.Handled = true;
            }
            return;
        }
    }
}
