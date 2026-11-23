namespace Direct2dCad.Application.Tools;

/// <summary>
/// The range tools accept for text and shape-text oblique angles. The slant is the tangent of the angle,
/// which grows without bound towards 90 degrees, and the renderer already clamps it at 85 degrees, so a
/// larger value would be stored but never drawn as asked.
/// </summary>
internal static class CadObliqueAngle
{
    internal const double MaximumDegrees = 85;

    internal static object Schema(string description) => new
    {
        type = "number",
        minimum = -MaximumDegrees,
        maximum = MaximumDegrees,
        description = $"{description}, from -{MaximumDegrees} to {MaximumDegrees}"
    };

    internal static double ToRadians(double degrees) =>
        double.IsFinite(degrees) && Math.Abs(degrees) <= MaximumDegrees
            ? degrees * Math.PI / 180.0
            : throw new ArgumentException(
                $"oblique_angle_degrees must be between -{MaximumDegrees} and {MaximumDegrees}.");
}
