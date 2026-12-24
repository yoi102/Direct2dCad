using System.Runtime.CompilerServices;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.VisualTree;
using Direct2dCad.Avalonia.Controls;
using Direct2dCad.Avalonia.Views;
using Direct2dCad.Avalonia.Views.Toolboxes;

namespace Direct2dCad.Avalonia.Services;

internal static class CadPanelKeyboard
{
    private static readonly ConditionalWeakTable<TextBox, BoxedText> InitialPropertyText = [];
    private static bool _installed;

    private sealed class BoxedText
    {
        public string? Value { get; set; }
    }

    internal static void Install()
    {
        if (_installed) return;
        _installed = true;
        InputElement.GotFocusEvent.AddClassHandler<TextBox>((textBox, _) =>
        {
            if (textBox is not CadPropertyNumberBox && IsPropertyEditor(textBox))
                InitialPropertyText.GetValue(textBox, static _ => new BoxedText()).Value = textBox.Text;
        });
    }

    internal static bool IsPropertyEditor(Control? control) => control is TextBox { IsReadOnly: false, AcceptsReturn: false } &&
        control.GetVisualAncestors().Any(ancestor => ancestor is PropertyInspector or
            Views.Generated.CadAnnotationParametersView or Views.Generated.CadEditParametersView ||
            ancestor is UserControl { DataContext: { } model } && model.GetType().Namespace == "Direct2dCad.ViewModels.Toolboxes.EntityProperty");

    internal static bool TryCommitProperty(Control? control)
    {
        if (!IsPropertyEditor(control)) return true;
        if (control is CadPropertyNumberBox number) return number.TryCommitEdit();
        if (control is TextBox textBox)
        {
            BindingOperations.GetBindingExpressionBase(textBox, TextBox.TextProperty)?.UpdateSource();
            if (DataValidationErrors.GetHasErrors(textBox)) return false;
            InitialPropertyText.GetValue(textBox, static _ => new BoxedText()).Value = textBox.Text;
            return true;
        }
        return !DataValidationErrors.GetHasErrors(control!);
    }

    internal static bool CancelProperty(Control? control)
    {
        if (!IsPropertyEditor(control)) return false;
        if (control is CadPropertyNumberBox number)
        {
            number.CancelEdit();
            return true;
        }
        if (control is TextBox textBox)
        {
            if (BindingOperations.GetBindingExpressionBase(textBox, TextBox.TextProperty) is { } binding)
                binding.UpdateTarget();
            else if (InitialPropertyText.TryGetValue(textBox, out var initial))
                textBox.Text = initial.Value;
            DataValidationErrors.SetErrors(textBox, null);
        }
        return true;
    }

    // Only passive panel surfaces opt in. An unhandled key in a list, button or
    // text editor does not mean the user intended to finish a CAD command.
    internal static bool CanConfirm(Control? control)
    {
        if (control is not (Panel or Border or TextBlock or ContentPresenter or UserControl or ScrollViewer or Window)) return false;
        return !control.GetVisualAncestors().Prepend(control).Any(ancestor => ancestor is
            TextBox or Button or MenuItem or RangeBase or Thumb or CadCanvas or AiView or TerminalView or NumericUpDown ||
            ancestor is ItemsControl and not TabControl);
    }
}
