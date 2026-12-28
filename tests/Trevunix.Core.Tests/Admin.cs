using System.Security.Principal;

namespace Trevunix.Core.Tests;

internal static class Admin
{
    public static void SkipIfNotElevated()
    {
        using var identity = WindowsIdentity.GetCurrent();
        if (!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
            Assert.Skip("Needs administrator rights.");
    }
}
