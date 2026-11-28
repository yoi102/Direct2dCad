using System.Collections.Concurrent;
using System.ComponentModel;
using System.Resources;

namespace Direct2dCad.Client.Common.Attributes;

public class LocalizedDescriptionAttribute : DescriptionAttribute
{
    // Attribute instances are recreated on every reflection lookup; share one manager per resource type.
    private static readonly ConcurrentDictionary<Type, ResourceManager> ResourceManagers = new();

    // ClientCommonTests reads this field by name through reflection, so it keeps its original name.
#pragma warning disable IDE1006
    private readonly ResourceManager resourceManager;
#pragma warning restore IDE1006
    private readonly string _resourceKey;

    public LocalizedDescriptionAttribute(string resourceKey, Type resourceType)
    {
        ArgumentNullException.ThrowIfNull(resourceKey);
        ArgumentNullException.ThrowIfNull(resourceType);
        resourceManager = ResourceManagers.GetOrAdd(resourceType, static type => new ResourceManager(type));
        _resourceKey = resourceKey;
    }

    public override string Description
    {
        get
        {
            var description = resourceManager.GetString(_resourceKey);
            return string.IsNullOrWhiteSpace(description) ? string.Format("[[{0}]]", _resourceKey) : description;
        }
    }
}
