using System.Windows.Automation;
using System.Windows.Automation.Peers;
using Direct2dCad.Lang;
using Direct2dCad.ViewModels;

namespace Direct2dCad.wpf.Controls;

public partial class CadCanvas
{
    /// <summary>The canvas is an Image to WPF; screen readers should meet a named, focusable drawing pane.</summary>
    protected override AutomationPeer OnCreateAutomationPeer() => new CadCanvasAutomationPeer(this);

    internal sealed class CadCanvasAutomationPeer(CadCanvas owner) : FrameworkElementAutomationPeer(owner)
    {
        protected override string GetClassNameCore() => nameof(CadCanvas);

        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Pane;

        protected override bool IsContentElementCore() => true;

        protected override bool IsControlElementCore() => true;

        protected override string GetNameCore()
        {
            var name = AutomationProperties.GetName(Owner);
            return string.IsNullOrWhiteSpace(name) ? CadUiText.Get(LangKeys.A11yDrawingCanvas) : name;
        }

        protected override string GetHelpTextCore()
        {
            var help = AutomationProperties.GetHelpText(Owner);
            if (!string.IsNullOrWhiteSpace(help)) return help;
            return ((CadCanvas)Owner).DocumentViewModel is { } document ? Describe(document) : string.Empty;
        }

        /// <summary>The current tool and its next step, e.g. "Current tool: Line. Specify next point".</summary>
        internal static string Describe(CadDocumentViewModel document) =>
            string.Format(CadUiText.Get(LangKeys.A11yCanvasToolStepFormat),
                document.CurrentToolNameDisplay, document.HasActiveDrawingTool ? document.CurrentStepPrompt : string.Empty).Trim();
    }
}
