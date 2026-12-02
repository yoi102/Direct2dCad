using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Direct2dCad.Db;
using Direct2dCad.Db.Cad;
using Direct2dCad.Db.Data.Entities;
using Direct2dCad.Db.Data.Styles.FillStyles;
using Direct2dCad.Db.Geometry;
using Direct2dCad.ViewModels.Services.Platform.Printing;
using Direct2dCad.wpf.Services.Printing;
using Direct2dCad.wpf.Services.Printing.Vector;

namespace Direct2dCad.Windows.IntegrationTests;

/// <summary>WPF print styles that must match the model and the screen.</summary>
[Trait("Category", "WindowsIntegration")]
public sealed class VectorPrintStyleTests
{
    private const int PagePixels = 200;

    [Fact]
    public async Task PrintedLinearGradientsReadTheirAngleInRadians()
    {
        // The model stores the gradient angle in radians (the fill tools convert from degrees, the SVG export
        // reads radians). WPF print read it as degrees, so a 90 degree gradient printed almost left to right.
        var pixels = await CadPrintService.RunOnStaThreadAsync(() =>
        {
            var document = CadDocument.Create("Printed gradient");
            var fill = document.CreateGradientFillStyle(
                "upwards", CadGradientKind.Linear, [new(0, CadColor.Red), new(1, CadColor.Blue)], gradientAngle: Math.PI / 2);
            document.AddRectangle(CadRectD.FromXYWH(0, 0, 100, 100), fillStyleId: fill);
            return Print(document, CadRectD.FromXYWH(0, 0, 100, 100));
        });

        // Angle 90 degrees runs from the first stop at the bottom to the last at the top, the same across a row.
        var top = At(pixels, 100, 10);
        var bottom = At(pixels, 100, 190);
        var left = At(pixels, 10, 100);
        var right = At(pixels, 190, 100);
        Assert.True(top.B > 200 && top.R < 60, $"top is B={top.B} R={top.R}, expected blue");
        Assert.True(bottom.R > 200 && bottom.B < 60, $"bottom is B={bottom.B} R={bottom.R}, expected red");
        Assert.True(Math.Abs(left.R - right.R) <= 8 && Math.Abs(left.B - right.B) <= 8,
            $"left is B={left.B} R={left.R}, right is B={right.B} R={right.R}; expected the same colour");
    }

    [Fact]
    public async Task PrintedTextFollowsItsStyleWidthFactorAndObliqueAngleLikeTheScreen()
    {
        // The screen scales and slants text by its style's width factor and oblique angle
        // (Direct2DTextServices.ResolveWidthAndShear); WPF print drew every style upright at width 1.
        var (pixels, normal, wide, slanted) = await CadPrintService.RunOnStaThreadAsync(() =>
        {
            var document = CadDocument.Create("Printed text styles");
            var normalStyle = document.CreateTextStyle("normal", "Arial", 10);
            var wideStyle = document.CreateTextStyle("wide", "Arial", 10, widthFactor: 2);
            var slantedStyle = document.CreateTextStyle("slanted", "Arial", 10, obliqueAngle: Math.PI / 6);
            var normalText = document.AddText("HHH", new CadPointD(5, 70), 10, textStyleId: normalStyle);
            var wideText = document.AddText("HHH", new CadPointD(5, 40), 10, textStyleId: wideStyle);
            var slantedText = document.AddText("III", new CadPointD(5, 10), 10, textStyleId: slantedStyle);
            using (var writeFactory = Vortice.DirectWrite.DWrite.DWriteCreateFactory<Vortice.DirectWrite.IDWriteFactory>())
                foreach (var text in new[] { normalText, wideText, slantedText })
                    if (Direct2dCad.Rendering.Direct2D.Resources.Direct2DTextServices.TryMeasureTextBounds(writeFactory, document, text, out var bounds))
                        text.SetLocalBounds(bounds);
            return (Print(document, CadRectD.FromXYWH(0, 0, 100, 100)), Rows(normalText), Rows(wideText), Rows(slantedText));
        });

        var normalInk = InkColumns(pixels, normal.Top, normal.Bottom);
        var wideInk = InkColumns(pixels, wide.Top, wide.Bottom);
        var ratio = (wideInk.Right - wideInk.Left) / (double)(normalInk.Right - normalInk.Left);
        Assert.InRange(ratio, 1.8, 2.2);

        // A 30 degree slant moves the tops of the upright strokes right of their feet.
        var ink = InkRows(pixels, slanted.Top, slanted.Bottom);
        var band = Math.Max(1, (ink.Bottom - ink.Top) / 4);
        var top = InkColumns(pixels, ink.Top, ink.Top + band);
        var bottom = InkColumns(pixels, ink.Bottom - band, ink.Bottom);
        Assert.True(top.Left - bottom.Left >= 4, $"tops start at x={top.Left}, feet at x={bottom.Left}; expected a slant");
    }

    // The pixel rows a text's bounds cover on the printed page (model 0..100 maps onto 200 pixels, y up).
    private static (int Top, int Bottom) Rows(CadText text) =>
        ((int)Math.Ceiling((100 - text.Bounds.MaxY) * 2), (int)Math.Floor((100 - text.Bounds.MinY) * 2));

    private static byte[] Print(CadDocument document, CadRectD paper)
    {
        var request = new CadPrintRequest(document.Name, document, paper, LayoutId.Default) { IsModelSpace = true };
        var visual = CadVectorPrintRenderer.CreateVisual(
            request, document.GetLayout(LayoutId.Default), new Rect(0, 0, PagePixels, PagePixels), embeddedRasterDpi: 96);
        var bitmap = new RenderTargetBitmap(PagePixels, PagePixels, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        var bgra = new byte[PagePixels * PagePixels * 4];
        bitmap.CopyPixels(bgra, PagePixels * 4, 0);
        return bgra;
    }

    private static (byte B, byte R) At(byte[] bgra, int x, int y) =>
        (bgra[(y * PagePixels + x) * 4], bgra[(y * PagePixels + x) * 4 + 2]);

    // The leftmost and rightmost columns with ink between two rows.
    private static (int Left, int Right) InkColumns(byte[] bgra, int top, int bottom)
    {
        int left = PagePixels, right = -1;
        for (var y = Math.Max(0, top); y <= Math.Min(PagePixels - 1, bottom); y++)
        for (var x = 0; x < PagePixels; x++)
        {
            if (!IsInk(bgra, x, y))
                continue;
            left = Math.Min(left, x);
            right = Math.Max(right, x);
        }
        Assert.True(right >= left, $"no ink between rows {top} and {bottom}");
        return (left, right);
    }

    // The first and last rows with ink between two rows.
    private static (int Top, int Bottom) InkRows(byte[] bgra, int top, int bottom)
    {
        int first = PagePixels, last = -1;
        for (var y = Math.Max(0, top); y <= Math.Min(PagePixels - 1, bottom); y++)
        for (var x = 0; x < PagePixels; x++)
        {
            if (!IsInk(bgra, x, y))
                continue;
            first = Math.Min(first, y);
            last = Math.Max(last, y);
        }
        Assert.True(last >= first, $"no ink between rows {top} and {bottom}");
        return (first, last);
    }

    // Any pixel not near white.
    private static bool IsInk(byte[] bgra, int x, int y)
    {
        var offset = (y * PagePixels + x) * 4;
        return bgra[offset] <= 160 || bgra[offset + 1] <= 160 || bgra[offset + 2] <= 160;
    }
}
