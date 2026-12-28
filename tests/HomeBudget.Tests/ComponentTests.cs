using System.Reflection;
using HomeBudget.Components;
using Microsoft.AspNetCore.Components;

namespace HomeBudget.Tests;

public class ComponentTests
{
    /// <summary>
    /// Blazor ends the connection when something that reads the address is added or removed while the address is changing,
    /// which is what switching accounts in the setup guide does to the parts of a step. Pages are safe, their parts aren't.
    /// </summary>
    [Fact]
    public void Only_pages_read_the_address()
    {
        var parts = typeof(SetupPage).Assembly.GetTypes()
            .Where(type => type.IsSubclassOf(typeof(ComponentBase)) && !type.IsAbstract && !type.GetCustomAttributes<RouteAttribute>().Any())
            .Where(type => type.GetProperties(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                .Any(property => property.IsDefined(typeof(SupplyParameterFromQueryAttribute))))
            .Select(type => type.Name);
        Assert.Empty(parts);
    }
}
