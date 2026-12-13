namespace Packwright.Core.Tests;

internal static class TestPaths
{
    public static string Fixtures => Path.Combine(AppContext.BaseDirectory, "Fixtures");

    public static string Msi => Path.Combine(Fixtures, "Installers", "ContosoAgent-2.4.1-x64.msi");

    public static string NsisExe => Path.Combine(Fixtures, "Installers", "FabrikamNotes-5.2.0-setup.exe");

    public static string ToolkitTemplate => Path.Combine(Fixtures, "Toolkit-4.1.8");

    public static string V4Template => Path.Combine(Fixtures, "Scripts", "Invoke-AppDeployToolkit-4.1.8.ps1");

    public static string V3Template => Path.Combine(Fixtures, "Scripts", "Deploy-Application-3.10.2.ps1");

    public static string NewTempDirectory()
    {
        var dir = Path.Combine(Path.GetTempPath(), "packwright-tests", Guid.NewGuid().ToString("N")[..12]);
        Directory.CreateDirectory(dir);
        return dir;
    }

    /// <summary>A toolkit folder that looks like the 4.1.8 template, with a placeholder launcher.</summary>
    public static string CreateToolkit()
    {
        var dir = NewTempDirectory();
        Packaging.ToolkitLibrary.CopyDirectory(ToolkitTemplate, dir);
        File.WriteAllBytes(Path.Combine(dir, "Invoke-AppDeployToolkit.exe"), [0x4D, 0x5A]);
        Directory.CreateDirectory(Path.Combine(dir, "Files"));
        Directory.CreateDirectory(Path.Combine(dir, "SupportFiles"));
        return dir;
    }
}
