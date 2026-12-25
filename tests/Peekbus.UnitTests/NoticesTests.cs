using System.Runtime.CompilerServices;
using System.Xml.Linq;

namespace Peekbus.UnitTests;

public sealed class NoticesTests
{
    [Fact]
    public void Every_package_in_the_app_is_in_the_notices()
    {
        var root = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(Here())!, "..", ".."));
        var notices = File.ReadAllLines(Path.Combine(root, "THIRD-PARTY-NOTICES.txt"));
        var versions = XDocument.Load(Path.Combine(root, "Directory.Packages.props")).Descendants("PackageVersion")
            .ToDictionary(package => package.Attribute("Include")!.Value, package => package.Attribute("Version")!.Value);
        var used = XDocument.Load(Path.Combine(root, "src", "Peekbus", "Peekbus.csproj")).Descendants("PackageReference")
            .Select(package => package.Attribute("Include")!.Value).ToList();
        Assert.NotEmpty(used);
        Assert.All(used, name => Assert.Contains($"{name} {versions[name]}", notices));
    }

    private static string Here([CallerFilePath] string path = "") => path;
}
