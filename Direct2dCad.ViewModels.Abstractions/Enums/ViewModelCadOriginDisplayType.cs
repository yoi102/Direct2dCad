using System.ComponentModel;
using Direct2dCad.Client.Common.Attributes;
using Direct2dCad.Client.Common.Converters;
using Direct2dCad.Lang.Strings;

namespace Direct2dCad.ViewModels.Enums;

[TypeConverter(typeof(EnumDescriptionTypeConverter))]
public enum ViewModelCadOriginDisplayType
{
    [LocalizedDescription("None", typeof(Strings))]
    None,
    [LocalizedDescription("Axes", typeof(Strings))]
    Axes,
    [LocalizedDescription("Marker", typeof(Strings))]
    Marker,
    [LocalizedDescription("AxesAndMarker", typeof(Strings))]
    AxesAndMarker
}
