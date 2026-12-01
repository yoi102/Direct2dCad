using System.Globalization;
using Direct2dCad.Db.Cad.Settings;
using Direct2dCad.Db.Geometry;
using Direct2dCad.Lang;
using Direct2dCad.Rendering.Transient;
using Direct2dCad.ViewModels.Enums;

namespace Direct2dCad.ViewModels;

public partial class CadDocumentViewModel
{
    private readonly List<CadPointD> _measurePoints = [];
    private string _measureSummaryText = "";

    public bool IsMeasureTool => CadCanvasToolMode == CadCanvasToolMode.Measure;
    public string MeasureSummaryText => _measureSummaryText;
    public bool HasMeasureSummary => IsMeasureTool && !string.IsNullOrEmpty(_measureSummaryText);
    private bool CanFinishMeasure => IsMeasureTool && _measurePoints.Count >= 2;

    private string MeasureInstruction =>
        CadUiText.Get(_measurePoints.Count == 0 ? "MeasureFirstPoint" : "MeasureNextPoint");

    private string MeasurePrompt =>
        string.IsNullOrEmpty(_measureSummaryText)
            ? CadUiText.Get("Measure") + ": " + MeasureInstruction
            : CadUiText.Get("Measure") + ": " + _measureSummaryText;

    private void BeginMeasureInteraction(CadCanvasToolMode mode)
    {
        ClearMeasureInteraction();
        if (mode == CadCanvasToolMode.Measure)
            UpdateMeasureSummary(null);
    }

    private void ClearMeasureInteraction()
    {
        _measurePoints.Clear();
        SetMeasureSummary("");
    }

    private bool HandleMeasurePoint(CadPointD world)
    {
        if (!IsMeasureTool)
            return false;

        _measurePoints.Add(world);
        UpdateMeasureSummary(null);
        StepInputError = "";
        ClearDynamicInputLocks();
        NotifyDrawingUx();
        RequestOverlayRender();
        return true;
    }

    private bool TryUndoMeasureStep()
    {
        if (!IsMeasureTool || _measurePoints.Count == 0)
            return false;

        _measurePoints.RemoveAt(_measurePoints.Count - 1);
        _lastCommandLineInputPoint = _measurePoints.Count > 0
            ? new CommandLine.CadCommandLinePoint(_measurePoints[^1].X, _measurePoints[^1].Y)
            : null;
        _dynamicInputStep = null;
        _objectSnap.Clear();
        UpdateMeasureSummary(null);
        StepInputError = "";
        RaiseInteractionStateChanged();
        RequestOverlayRender();
        return true;
    }

    private bool CompleteMeasureInteraction()
    {
        if (!IsMeasureTool)
            return false;

        if (_measurePoints.Count >= 2 && !string.IsNullOrEmpty(_measureSummaryText))
            PublishInteractionActivity($"{CadUiText.Get("Measure")}: {_measureSummaryText}");
        _measurePoints.Clear();
        _lastCommandLineInputPoint = null;
        _dynamicInputStep = null;
        SetMeasureSummary("");
        NotifyDrawingUx();
        RequestOverlayRender();
        return true;
    }

    private void UpdateMeasureSummary(CadPointD? livePointer)
    {
        if (!IsMeasureTool || _measurePoints.Count == 0)
        {
            SetMeasureSummary("");
            return;
        }

        var unit = DocumentUnit;
        var unitSymbol = CadUnitConversion.GetSymbol(unit);
        var lenFormat = "0." + new string('#', Math.Clamp(DocumentLengthPrecision, 0, 6));
        var angFormat = "0." + new string('#', Math.Clamp(DocumentAnglePrecision, 0, 4));
        string FmtLen(double mm) => CadUnitConversion.FromMillimeters(mm, unit).ToString(lenFormat, CultureInfo.CurrentCulture) + unitSymbol;

        var start = _measurePoints[^1];
        CadPointD end;
        if (livePointer is { } ptr)
            end = ptr;
        else if (_measurePoints.Count >= 2)
        {
            start = _measurePoints[^2];
            end = _measurePoints[^1];
        }
        else
        {
            SetMeasureSummary("");
            return;
        }

        var delta = end - start;
        var dist = delta.Length;
        var angleDeg = dist > 1e-12 ? (Math.Atan2(delta.Y, delta.X) * 180.0 / Math.PI + 360.0) % 360.0 : 0;

        var summary = string.Format(
            CultureInfo.CurrentCulture,
            CadUiText.Get("MeasureResultFormat"),
            FmtLen(dist),
            FmtLen(delta.X),
            FmtLen(delta.Y),
            angleDeg.ToString(angFormat, CultureInfo.CurrentCulture));

        var effectiveCount = _measurePoints.Count + (livePointer.HasValue ? 1 : 0);
        if (effectiveCount >= 3)
        {
            var totalLen = 0.0;
            for (var i = 1; i < _measurePoints.Count; i++)
                totalLen += _measurePoints[i].DistanceTo(_measurePoints[i - 1]);
            if (livePointer is { } lp)
                totalLen += lp.DistanceTo(_measurePoints[^1]);

            var areaMm2 = ComputePolygonAreaMm2(_measurePoints, livePointer);
            var scaleToUnit = CadUnitConversion.FromMillimeters(1.0, unit);
            var areaUnit2 = areaMm2 * scaleToUnit * scaleToUnit;
            var areaText = areaUnit2.ToString(lenFormat, CultureInfo.CurrentCulture) + unitSymbol + "²";

            summary += "  |  " + string.Format(
                CultureInfo.CurrentCulture,
                CadUiText.Get("MeasureAreaFormat"),
                FmtLen(totalLen),
                areaText);
        }

        SetMeasureSummary(summary);
    }

    internal static double ComputePolygonAreaMm2(IReadOnlyList<CadPointD> committed, CadPointD? livePoint)
    {
        var count = committed.Count + (livePoint.HasValue ? 1 : 0);
        if (count < 3)
            return 0;

        CadPointD At(int index) => index < committed.Count ? committed[index] : livePoint!.Value;

        double sum = 0;
        for (var i = 0; i < count; i++)
        {
            var a = At(i);
            var b = At((i + 1) % count);
            sum += a.X * b.Y - b.X * a.Y;
        }
        return Math.Abs(sum) * 0.5;
    }

    private void SetMeasureSummary(string value)
    {
        if (string.Equals(_measureSummaryText, value, StringComparison.Ordinal))
            return;
        _measureSummaryText = value;
        OnPropertyChanged(nameof(MeasureSummaryText));
        OnPropertyChanged(nameof(HasMeasureSummary));
        OnPropertyChanged(nameof(CurrentStepPrompt));
        OnPropertyChanged(nameof(EditInstruction));
    }

    private void AddMeasurePreview(List<CadTransientItem> items, CadPointD pointer)
    {
        if (!IsMeasureTool)
            return;

        var hasLivePointer = _currentMousePoint is not null;
        UpdateMeasureSummary(_measurePoints.Count > 0 && hasLivePointer ? pointer : null);

        foreach (var pt in _measurePoints)
            AddEditPointMarker(items, pt);

        for (var i = 1; i < _measurePoints.Count; i++)
            items.Add(new CadTransientLine(_measurePoints[i - 1], _measurePoints[i], EditResultStyle));

        if (_measurePoints.Count > 0 && hasLivePointer)
        {
            var anchor = _measurePoints[^1];
            items.Add(new CadTransientLine(anchor, pointer, EditResultStyle));
            var corner = new CadPointD(pointer.X, anchor.Y);
            if (Math.Abs(pointer.X - anchor.X) > 1e-6 && Math.Abs(pointer.Y - anchor.Y) > 1e-6)
            {
                items.Add(new CadTransientLine(anchor, corner, CadTransientStyle.Construction));
                items.Add(new CadTransientLine(corner, pointer, CadTransientStyle.Construction));
            }
            if (_measurePoints.Count >= 2)
                items.Add(new CadTransientLine(pointer, _measurePoints[0], CadTransientStyle.Construction));
        }
    }
}
