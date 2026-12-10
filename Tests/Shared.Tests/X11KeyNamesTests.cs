using Remotely.Desktop.Native.Linux;

namespace Remotely.Shared.Tests;

[TestClass]
public class X11KeyNamesTests
{
    [DataTestMethod]
    [DataRow("Meta", "Super_L")]
    [DataRow("a", "a")]
    [DataRow("F12", "F12")]
    public void MapsBrowserKeysToX11Names(string input, string expected)
    {
        Assert.AreEqual(expected, X11KeyNames.FromBrowserKey(input));
    }
}
