using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Direct2dCad.Avalonia.Controls;
using Direct2dCad.ViewModels;
using Direct2dCad.ViewModels.Toolboxes;

namespace Direct2dCad.Avalonia.Views;

internal sealed class PropertyInspector : ContentControl, IDisposable
{
    private readonly EntityPropertiesToolboxViewModel _model;
    private CadDocumentViewModel? _document;
    private object? _entity;
    private readonly StackPanel _forms = new();
    private readonly ContentControl _parameters = new();
    private readonly Grid _properties = new();
    private readonly Dictionary<Type, Control> _propertyViews = [];
    private Control? _activePropertyView;
    private readonly Button _unlock = new() { Margin = new Thickness(12, 8, 12, 0), HorizontalAlignment = HorizontalAlignment.Left, IsVisible = false };
    private readonly TextBlock _empty = new() { Margin = new Thickness(12, 8), TextWrapping = TextWrapping.Wrap, Opacity = .7 };
    private readonly StackPanel _association = new()
    {
        Orientation = Orientation.Horizontal,
        HorizontalAlignment = HorizontalAlignment.Right,
        Margin = new Thickness(12, 6, 12, 8)
    };
    private readonly Button _reassociate = new() { Content = new CadIcon { Kind = "LinkVariant" } }, _detach = new()
    {
        Content = new CadIcon { Kind = "LinkVariantOff" }
    };
    private readonly Grid _surface = new() { RowDefinitions = RowDefinitions.Parse("*,Auto") };
    // The curve-edit panel is not hosted here: like WPF (CadDocumentView), only the canvas shows it.
    private Control? _annotationView;
    public PropertyInspector(EntityPropertiesToolboxViewModel model)
    {
        DataContext = _model = model;
        Classes.Add("cadProperties");
        _forms.Children.Add(_parameters); _forms.Children.Add(_unlock); _forms.Children.Add(_properties);
        global::Avalonia.Automation.AutomationProperties.SetAutomationId(_unlock, "UnlockSelectedEntitiesButton");
        Loc.Track(_unlock, Button.ContentProperty, "Unlock");
        _surface.Children.Add(
            new ScrollViewer { Content = _forms, HorizontalScrollBarVisibility = global::Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled });
        _surface.Children.Add(_empty);
        global::Avalonia.Automation.AutomationProperties.SetAutomationId(_empty, "EntityPropertiesEmptyHint");
        Loc.Track(_empty, TextBlock.TextProperty, "DrawingAssistantEmpty");
        Loc.Track(_reassociate, ToolTip.TipProperty, "Reassociate"); Loc.Track(_detach, ToolTip.TipProperty, "DetachAssociation");
        _reassociate.Classes.Add("toolIcon"); _detach.Classes.Add("toolIcon");
        global::Avalonia.Automation.AutomationProperties.SetAutomationId(_reassociate, "ReassociateDimensionButton");
        global::Avalonia.Automation.AutomationProperties.SetAutomationId(_detach, "DetachDimensionButton");
        _association.Children.Add(_reassociate); _association.Children.Add(_detach); Grid.SetRow(_association, 1); _surface.Children.Add(_association);
        Content = _surface;
        model.PropertyChanged += ModelChanged;
        AttachDocument(showEntity: true);
    }
    private void ModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        // The toolbox reports the new document before it replaces Entity, which then still is a panel of the
        // document being left: binding it here kept that document alive in a hidden view after it closed.
        // The Entity change that follows shows the new document's panel.
        if (e.PropertyName == nameof(EntityPropertiesToolboxViewModel.DocumentViewModel)) AttachDocument(showEntity: false);
        else if (e.PropertyName == nameof(EntityPropertiesToolboxViewModel.Entity)) SyncEntityView();
    }
    private void AttachDocument(bool showEntity)
    {
        var previousDocument = _document;
        if (_document is not null) _document.PropertyChanged -= DocumentChanged;
        _document = _model.DocumentViewModel;
        if (_document is not null) _document.PropertyChanged += DocumentChanged;
        if (!ReferenceEquals(previousDocument, _document))
        {
            HideActivePropertyView();
            _entity = null;
            foreach (var view in _propertyViews.Values)
                view.DataContext = null;
        }
        if (_document is null)
        {
            if (_annotationView is not null)
            {
                _annotationView.IsVisible = false;
                _annotationView.DataContext = null;
            }
        }
        else
        {
            _annotationView ??= new Generated.CadAnnotationParametersView { IsVisible = false };
            _annotationView.DataContext = _document;
            if (!ReferenceEquals(_parameters.Content, _annotationView))
                _parameters.Content = _annotationView;
        }
        _reassociate.Command = _document?.ReassociateDimensionCommand; _detach.Command = _document?.DetachDimensionCommand;
        _unlock.Command = _document?.UnlockSelectedEntitiesCommand;
        RefreshChrome();
        if (showEntity)
            SyncEntityView();
    }
    private void DocumentChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(CadDocumentViewModel.IsDimensionContext) or nameof(CadDocumentViewModel.CadCanvasToolMode)
            or nameof(CadDocumentViewModel.HasSelectedDimension) or nameof(CadDocumentViewModel.CanEditDocument)
            or nameof(CadDocumentViewModel.CanEditDimensionParameters) or nameof(CadDocumentViewModel.HasLockedSelectedEntities)) RefreshChrome();
    }
    private void RefreshChrome()
    {
        _empty.IsVisible = _document is null;
        _forms.IsVisible = _document is not null;
        if (_annotationView is not null)
            _annotationView.IsVisible = _document is { IsDimensionContext: true };
        _unlock.IsVisible = _document?.HasLockedSelectedEntities == true;
        _properties.IsEnabled = _document?.CanEditDocument == true;
        _association.IsVisible = _document?.HasSelectedDimension == true; _association.IsEnabled = _document?.CanEditDimensionParameters == true;
    }
    // Keep one mounted view per entity property ViewModel type and toggle IsVisible + DataContext.
    // Rebuilding or detaching/reattaching views on every click re-runs all Fluent/Material templates (~210-260 ms -> <1 ms).
    private void SyncEntityView()
    {
        if (ReferenceEquals(_entity, _model.Entity))
            return;

        _entity = _model.Entity;
        if (_entity is null)
        {
            HideActivePropertyView();
            return;
        }

        var type = _entity.GetType();
        if (!_propertyViews.TryGetValue(type, out var view))
        {
            view = KnownViews.Create(_entity);
            if (view is not null)
            {
                view.IsVisible = false;
                _propertyViews[type] = view;
                _properties.Children.Add(view);
            }
        }

        if (!ReferenceEquals(_activePropertyView, view))
        {
            HideActivePropertyView();
            _activePropertyView = view;
        }

        if (view is not null)
        {
            if (!ReferenceEquals(view.DataContext, _entity))
                view.DataContext = _entity;
            view.IsVisible = true;
        }
    }
    private void HideActivePropertyView()
    {
        if (_activePropertyView is null)
            return;

        _activePropertyView.IsVisible = false;
        _activePropertyView = null;
    }
    public void Dispose()
    {
        _model.PropertyChanged -= ModelChanged;
        if (_document is not null) _document.PropertyChanged -= DocumentChanged;
        HideActivePropertyView();
        foreach (var view in _propertyViews.Values)
            view.DataContext = null;
        if (_annotationView is not null)
            _annotationView.DataContext = null;
    }
}


