using System.Reflection;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Controllers;

namespace MyMascada.WebAPI.OAuth;

/// <summary>Removes the given controllers, so their routes do not exist at all.</summary>
public sealed class ExcludeControllersFeatureProvider(params Type[] excluded) : IApplicationFeatureProvider<ControllerFeature>
{
    public void PopulateFeature(IEnumerable<ApplicationPart> parts, ControllerFeature feature)
    {
        foreach (var type in excluded)
            feature.Controllers.Remove(type.GetTypeInfo());
    }
}
