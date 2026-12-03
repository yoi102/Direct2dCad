namespace Direct2dCad.wpf.Converters;

internal sealed class DefaultToBooleanConverter : DefaultConverter<bool>
{
    // True while the value is its default (false, null, 0): enables an action only while a flag is off.
    public static readonly DefaultToBooleanConverter TrueForDefaultInstance = new() { DefaultValue = true, NonDefaultValue = false };

    public DefaultToBooleanConverter() : base(false, true)
    {
    }
}
