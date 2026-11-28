using System.ComponentModel;
using Direct2dCad.Client.Common.Attributes;
using Direct2dCad.Client.Common.Converters;
using Direct2dCad.Lang.Strings;

namespace Direct2dCad.ViewModels.Enums;


[TypeConverter(typeof(EnumDescriptionTypeConverter))]
public enum ViewModelCadOriginLinePattern
{
    [LocalizedDescription("Solid", typeof(Strings))]
    Solid,
    [LocalizedDescription("Dash", typeof(Strings))]
    Dash,
    [LocalizedDescription("Dot", typeof(Strings))]
    Dot,
    [LocalizedDescription("DashDot", typeof(Strings))]
    DashDot
}
