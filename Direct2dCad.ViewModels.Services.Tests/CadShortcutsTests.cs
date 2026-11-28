using Direct2dCad.Client.Common.Settings;
using Direct2dCad.ViewModels.Services.Input;

namespace Direct2dCad.ViewModels.Services.Tests;

public sealed class CadShortcutsTests
{
    [Fact]
    public void EachGestureMapsToOneActionPerScope()
    {
        CadShortcuts.ResetToDefaults();
        Assert.All(CadShortcuts.All.GroupBy(s => (s.Scope, s.Key, s.Modifiers)), group => Assert.Single(group));
        Assert.DoesNotContain(CadShortcuts.All, s => s.Key == CadKey.None);
        Assert.Equal(CadShortcuts.Definitions.Count, CadShortcuts.Definitions.Select(d => d.Id).Distinct(StringComparer.Ordinal).Count());
    }

    [Fact]
    public void FindIsExactAboutModifiers()
    {
        CadShortcuts.ResetToDefaults();
        Assert.Equal(CadShortcutAction.Undo, CadShortcuts.Find(CadShortcutScope.Canvas, CadKey.Z, CadKeyModifiers.Control)?.Action);
        Assert.Equal(CadShortcutAction.Redo, CadShortcuts.Find(CadShortcutScope.Canvas, CadKey.Z, CadKeyModifiers.Control | CadKeyModifiers.Shift)?.Action);
        Assert.Null(CadShortcuts.Find(CadShortcutScope.Canvas, CadKey.Z, CadKeyModifiers.Control | CadKeyModifiers.Alt));
        Assert.Null(CadShortcuts.Find(CadShortcutScope.Canvas, CadKey.None, CadKeyModifiers.None));
        Assert.Null(CadShortcuts.Find(CadShortcutScope.Terminal, CadKey.Enter, (CadKeyModifiers)(-1)));
    }

    [Fact]
    public void GestureTextUsesTheInvariantKeyGestureFormat()
    {
        CadShortcuts.ResetToDefaults();
        Assert.Equal("Ctrl+N", CadShortcuts.NewGesture);
        Assert.Equal("Ctrl+Shift+S", CadShortcuts.SaveAsGesture);
        Assert.Equal("Ctrl+W", CadShortcuts.CloseDocumentGesture);
        Assert.Equal("Ctrl+,", CadShortcuts.OpenSettingsGesture);
        Assert.Equal("Ctrl+J", CadShortcuts.ForToolbox("toolbox.command-line")?.DisplayGesture);
        Assert.Equal("Ctrl+Shift+L", CadShortcuts.ForToolbox("toolbox.layers")?.DisplayGesture);
        Assert.Equal("L", CadShortcuts.ForToolMode("Line")?.DisplayGesture);
        Assert.Equal("F3", CadShortcuts.GetDisplayGesture("canvas.ToggleObjectSnap"));
        Assert.Equal("Ctrl+0", CadShortcuts.GetDisplayGesture("canvas.FitToWindow"));
    }

    [Fact]
    public void EveryCatalogToolboxHasAToggleGesture()
    {
        CadShortcuts.ResetToDefaults();
        var ids = CadShortcuts.All.Where(s => s.Action == CadShortcutAction.ToggleToolbox).Select(s => s.ToolboxId).ToHashSet();
        Assert.Equal(10, ids.Count);
        Assert.DoesNotContain(null, ids);
    }

    [Fact]
    public void FormatAndParseGestureRoundTripEveryKey()
    {
        foreach (var key in Enum.GetValues<CadKey>())
        {
            if (key == CadKey.None)
                continue;
            var formatted = CadShortcuts.FormatGesture(key, CadKeyModifiers.Control | CadKeyModifiers.Shift);
            Assert.True(CadShortcuts.TryParseGesture(formatted, out var parsedKey, out var parsedModifiers), $"Failed to parse '{formatted}' for {key}");
            Assert.Equal(key, parsedKey);
            Assert.Equal(CadKeyModifiers.Control | CadKeyModifiers.Shift, parsedModifiers);
        }
    }

    [Fact]
    public void IsGestureAllowedEnforcesScopeAndSystemReservations()
    {
        Assert.False(CadShortcuts.IsGestureAllowed(CadShortcutScope.Application, CadKey.L, CadKeyModifiers.None, out var appErr));
        Assert.Equal("ShortcutApplicationRequiresModifier", appErr);
        Assert.False(CadShortcuts.IsGestureAllowed(CadShortcutScope.Application, CadKey.C, CadKeyModifiers.Control, out var textErr));
        Assert.Equal("ShortcutReservedTextEditing", textErr);
        Assert.False(CadShortcuts.IsGestureAllowed(CadShortcutScope.Application, CadKey.Tab, CadKeyModifiers.Control, out _));
        Assert.False(CadShortcuts.IsGestureAllowed(CadShortcutScope.Canvas, CadKey.Escape, CadKeyModifiers.None, out _));
        Assert.False(CadShortcuts.IsGestureAllowed(CadShortcutScope.Canvas, CadKey.F4, CadKeyModifiers.Alt, out _));

        Assert.True(CadShortcuts.IsGestureAllowed(CadShortcutScope.Application, CadKey.F2, CadKeyModifiers.None, out _));
        Assert.True(CadShortcuts.IsGestureAllowed(CadShortcutScope.Application, CadKey.L, CadKeyModifiers.Alt, out _));
        Assert.True(CadShortcuts.IsGestureAllowed(CadShortcutScope.Canvas, CadKey.L, CadKeyModifiers.None, out _));
        Assert.True(CadShortcuts.IsGestureAllowed(CadShortcutScope.Canvas, CadKey.None, CadKeyModifiers.None, out _));
    }

    [Fact]
    public void ApplyOverridesUnbindsAndRestoresDefaultsCleanly()
    {
        try
        {
            var settings = new CadShortcutSettings
            {
                Bindings = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["tool.Line"] = "Ctrl+Alt+L",
                    ["tool.Spline"] = "S",
                    ["toolbox.layers"] = "",
                    ["app.OpenSettings"] = "Alt+P",
                    ["canvas.Redo"] = "Ctrl+Shift+R"
                }
            };

            CadShortcuts.Apply(settings);

            Assert.Null(CadShortcuts.Find(CadShortcutScope.Canvas, CadKey.L, CadKeyModifiers.None));
            Assert.Equal("Line", CadShortcuts.Find(CadShortcutScope.Canvas, CadKey.L, CadKeyModifiers.Control | CadKeyModifiers.Alt)?.ToolMode);
            Assert.Equal("Spline", CadShortcuts.Find(CadShortcutScope.Canvas, CadKey.S, CadKeyModifiers.None)?.ToolMode);
            Assert.Null(CadShortcuts.ForToolbox("toolbox.layers"));
            Assert.Equal("Alt+P", CadShortcuts.OpenSettingsGesture);
            // Customizing Redo drops its default secondary alias (Ctrl+Shift+Z) as well.
            Assert.Null(CadShortcuts.Find(CadShortcutScope.Canvas, CadKey.Z, CadKeyModifiers.Control | CadKeyModifiers.Shift));
            Assert.Equal(CadShortcutAction.Redo, CadShortcuts.Find(CadShortcutScope.Canvas, CadKey.R, CadKeyModifiers.Control | CadKeyModifiers.Shift)?.Action);
        }
        finally
        {
            CadShortcuts.ResetToDefaults();
        }

        Assert.Equal("L", CadShortcuts.ForToolMode("Line")?.DisplayGesture);
        Assert.Equal("Ctrl+Shift+L", CadShortcuts.ForToolbox("toolbox.layers")?.DisplayGesture);
    }

    [Fact]
    public void ValidateRejectsUnknownIdsMalformedOrDisallowedGesturesAndConflicts()
    {
        // Default / empty / valid overrides and explicit unbinds pass validation.
        Assert.Null(CadShortcuts.Validate(null));
        Assert.Null(CadShortcuts.Validate(new CadShortcutSettings()));
        Assert.Null(CadShortcuts.Validate(new CadShortcutSettings
        {
            Bindings = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["tool.Spline"] = "S",
                ["toolbox.layers"] = "",
                ["app.OpenSettings"] = "Alt+P",
                ["tool.Line"] = "Ctrl+Alt+L"
            }
        }));

        // Unknown ID is rejected.
        Assert.NotNull(CadShortcuts.Validate(new CadShortcutSettings
        {
            Bindings = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["tool.DoesNotExist"] = "S"
            }
        }));

        // Malformed gesture text is rejected.
        Assert.NotNull(CadShortcuts.Validate(new CadShortcutSettings
        {
            Bindings = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["tool.Spline"] = "Ctrl+NotAKey"
            }
        }));

        // Application bare key is rejected.
        Assert.NotNull(CadShortcuts.Validate(new CadShortcutSettings
        {
            Bindings = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["app.Save"] = "S"
            }
        }));

        // Same-scope conflict with an existing default binding is rejected.
        Assert.NotNull(CadShortcuts.Validate(new CadShortcutSettings
        {
            Bindings = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["tool.Spline"] = "L"
            }
        }));

        // Resolving the conflict by unbinding or rebinding the previous owner passes.
        Assert.Null(CadShortcuts.Validate(new CadShortcutSettings
        {
            Bindings = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["tool.Spline"] = "L",
                ["tool.Line"] = ""
            }
        }));

        // Cross-scope Canvas <-> DynamicInput conflict (e.g., F4 = NextSnapCandidate) is rejected.
        Assert.NotNull(CadShortcuts.Validate(new CadShortcutSettings
        {
            Bindings = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["tool.Spline"] = "F4"
            }
        }));
    }
}
