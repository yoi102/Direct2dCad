using System.ComponentModel;
using Direct2dCad.Client.Common.Attributes;
using Direct2dCad.Client.Common.Converters;
using Direct2dCad.Lang.Strings;

namespace Direct2dCad.ViewModels.Enums;


[TypeConverter(typeof(EnumDescriptionTypeConverter))]
public enum ViewModelCadOriginMarkerType
{
    [LocalizedDescription("Cross", typeof(Strings))]
    Cross,
    [LocalizedDescription("X", typeof(Strings))]
    X,
    [LocalizedDescription("Circle", typeof(Strings))]
    Circle,
    [LocalizedDescription("Square", typeof(Strings))]
    Square
}
