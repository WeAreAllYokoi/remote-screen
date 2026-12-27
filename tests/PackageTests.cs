using System.IO.Compression;
using System.Text.Json;
using ADMG101.ModApi;

namespace EmeraldExpansion.Mods.RemoteScreen.Tests;

/// <summary>What the game loads: the package the build made.</summary>
public class PackageTests
{
    private static readonly System.Reflection.Assembly Built = typeof(RemoteScreenMod).Assembly;

    [Fact]
    public void ThePackageHoldsTheManifestAndTheModAndNothingElse()
    {
        using var package = Open();
        Assert.Equal(["mod.json", "remote-screen.dll"], package.Entries.Select(entry => entry.FullName).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void TheManifestSaysWhatWasBuilt()
    {
        using var package = Open();
        using var manifest = JsonDocument.Parse(package.GetEntry("mod.json")!.Open());
        var root = manifest.RootElement;
        Assert.Equal(Built.GetName().Name, root.GetProperty("id").GetString());
        Assert.Equal(Built.GetName().Version!.ToString(3), root.GetProperty("version").GetString());
        Assert.Equal("emerald-expansion", root.GetProperty("game_id").GetString());

        // A game that carries an older SDK than the mod was built on can't run it
        var sdk = Built.GetReferencedAssemblies().Single(assembly => assembly.Name == "EmeraldExpansion.Sdk").Version!;
        Assert.Equal([$"emerald-expansion-sdk:^{sdk.ToString(3)}"], root.GetProperty("dependencies").EnumerateArray().Select(d => d.GetString()));
    }

    [Fact]
    public void TheModHasOneEntryPoint() =>
        Assert.Equal(typeof(RemoteScreenMod), Assert.Single(Built.GetExportedTypes(), type => typeof(IMod).IsAssignableFrom(type)));

    private static ZipArchive Open() =>
        ZipFile.OpenRead(Path.Combine(AppContext.BaseDirectory, "package", $"remote-screen-{Built.GetName().Version!.ToString(3)}.zip"));
}
