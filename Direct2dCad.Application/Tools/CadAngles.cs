namespace Direct2dCad.Application.Tools;

/// <summary>Converts the degrees tools accept into the radians the document stores.</summary>
internal static class CadAngles
{
    /// <summary>
    /// A direction is periodic, so an angle beyond one turn is first reduced to less than one turn.
    /// Multiplying a huge but finite angle by pi overflowed to infinity, which then failed deep inside
    /// the geometry code with an internal error instead of naming the argument or giving the same direction.
    /// Angles within one turn are converted exactly as before.
    /// </summary>
    internal static double ToRadians(double degrees) =>
        (Math.Abs(degrees) <= 360.0 ? degrees : degrees % 360.0) * Math.PI / 180.0;
}
