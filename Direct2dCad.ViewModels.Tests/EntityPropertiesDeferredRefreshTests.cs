using System.Globalization;
using Direct2dCad.Lang;
using Direct2dCad.ViewModels.Toolboxes.EntityProperty;

namespace Direct2dCad.ViewModels.Tests;

/// <summary>
/// Every selection change built the properties panel for the new selection, shown or not. A toolbox the user has
/// closed keeps what it showed and builds the current panel when it is opened again. A toolbox no host ever
/// opened (tools and tests without a window) keeps following the selection.
/// </summary>
public sealed class EntityPropertiesDeferredRefreshTests
{
    [Fact]
    public void AClosedToolboxBuildsThePanelOfTheCurrentSelectionWhenItIsOpened()
    {
        using var context = new CadToolboxTestContext();
        var document = context.Document.CadEditor.Document;
        var circle = document.AddCircle(new(0, 0), 3);
        var line = document.AddLine(new(0, 0), new(10, 5));
        context.Properties.Attach(context.Document);
        context.Properties.IsOpen = true;
        context.Document.SelectEntities([circle.Id]);
        var shown = Assert.IsType<CirclePropertyViewModel>(context.Properties.Entity);

        context.Properties.IsOpen = false;
        var notified = 0;
        context.Properties.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(context.Properties.Entity)) notified++;
        };
        context.Document.SelectEntities([line.Id]);
        context.Document.SelectEntities([]);
        context.Document.SelectEntities([line.Id]);
        Assert.Same(shown, context.Properties.Entity);
        Assert.Equal(0, notified);

        context.Properties.IsOpen = true;
        Assert.Equal(line.Id, Assert.IsType<LinePropertyViewModel>(context.Properties.Entity).EntityId);
        Assert.Equal(1, notified);

        // Opened, it follows the selection again.
        context.Document.SelectEntities([circle.Id]);
        Assert.Equal(circle.Id, Assert.IsType<CirclePropertyViewModel>(context.Properties.Entity).EntityId);
    }

    [Fact]
    public void AClosedToolboxShowsAnEditOfItsEntityWhenItIsOpened()
    {
        using var context = new CadToolboxTestContext();
        var circle = context.Document.CadEditor.Document.AddCircle(new(0, 0), 3);
        context.Properties.Attach(context.Document);
        context.Properties.IsOpen = true;
        context.Document.SelectEntities([circle.Id]);
        var panel = Assert.IsType<CirclePropertyViewModel>(context.Properties.Entity);
        Assert.Equal(3, panel.Radius, 9);

        context.Properties.IsOpen = false;
        context.Document.CadEditor.SetCircleGeometry(circle.Id, new(5, 5), 8);
        context.Publish();
        Assert.Equal(3, panel.Radius, 9);

        context.Properties.IsOpen = true;
        Assert.Same(panel, context.Properties.Entity);
        Assert.Equal(8, panel.Radius, 9);
    }

    [Fact]
    public void AClosedToolboxLetsGoOfTheDocumentItLeaves()
    {
        // The panel holds its document. Waiting for the toolbox to open would keep a closed drawing alive.
        using var context = new CadToolboxTestContext();
        using var other = new CadToolboxTestContext();
        var circle = context.Document.CadEditor.Document.AddCircle(new(0, 0), 3);
        var line = other.Document.CadEditor.Document.AddLine(new(0, 0), new(10, 5));
        other.Document.SelectEntities([line.Id]);
        context.Properties.Attach(context.Document);
        context.Properties.IsOpen = true;
        context.Document.SelectEntities([circle.Id]);
        Assert.IsType<CirclePropertyViewModel>(context.Properties.Entity);

        context.Properties.IsOpen = false;
        context.Properties.Attach(other.Document);
        Assert.Null(context.Properties.Entity);

        context.Properties.IsOpen = true;
        Assert.Equal(line.Id, Assert.IsType<LinePropertyViewModel>(context.Properties.Entity).EntityId);

        context.Properties.IsOpen = false;
        context.Properties.Attach(null);
        Assert.Null(context.Properties.Entity);
        context.Properties.IsOpen = true;
        Assert.Null(context.Properties.Entity);
    }

    [Fact]
    public void AToolboxNoHostOpenedFollowsTheSelection()
    {
        using var context = new CadToolboxTestContext();
        var document = context.Document.CadEditor.Document;
        var circle = document.AddCircle(new(0, 0), 3);
        var line = document.AddLine(new(0, 0), new(10, 5));
        context.Properties.Attach(context.Document);
        Assert.False(context.Properties.IsOpen);

        context.Document.SelectEntities([circle.Id]);
        Assert.IsType<CirclePropertyViewModel>(context.Properties.Entity);
        context.Document.SelectEntities([line.Id]);
        Assert.IsType<LinePropertyViewModel>(context.Properties.Entity);
    }

    [Fact]
    public void AClosedToolboxTakesALanguageChangeWhenItIsOpened()
    {
        var previous = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("en-US");
            CadUiText.NotifyLanguageChanged();
            using var context = new CadToolboxTestContext();
            var circle = context.Document.CadEditor.Document.AddCircle(new(0, 0), 3);
            context.Properties.Attach(context.Document);
            context.Properties.IsOpen = true;
            context.Document.SelectEntities([circle.Id]);
            var panel = Assert.IsType<CirclePropertyViewModel>(context.Properties.Entity);
            var english = panel.FillStyleOptions[0].Name;

            context.Properties.IsOpen = false;
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("ja-JP");
            CadUiText.NotifyLanguageChanged();
            context.Properties.IsOpen = true;

            var reopened = Assert.IsType<CirclePropertyViewModel>(context.Properties.Entity);
            Assert.NotEqual(english, reopened.FillStyleOptions[0].Name);
        }
        finally
        {
            CultureInfo.CurrentUICulture = previous;
            CadUiText.NotifyLanguageChanged();
        }
    }
}
