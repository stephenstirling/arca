using Arca.Core;
using Xunit;

namespace Arca.Core.Tests;

public class FileAssociationsTests
{
    private const string Exe = @"C:\Users\me\AppData\Local\Integra\apps\arca\0.2.0\Arca.exe";

    [Fact]
    public void Open_command_quotes_both_the_exe_and_the_file()
    {
        var plan = FileAssociations.Plan(Exe);
        var command = plan.Single(e => e.Key == FileAssociations.ProgIdKey + @"\shell\open\command").Value;
        Assert.Equal($"\"{Exe}\" \"%1\"", command);
    }

    [Fact]
    public void Every_extension_is_offered_in_open_with_and_default_apps()
    {
        var plan = FileAssociations.Plan(Exe);
        foreach (var ext in FileAssociations.Extensions)
        {
            Assert.Contains(new RegistryEntry(FileAssociations.OpenWithProgidsKey(ext), FileAssociations.ProgId, ""), plan);
            Assert.Contains(new RegistryEntry(FileAssociations.CapabilitiesKey + @"\FileAssociations", ext, FileAssociations.ProgId), plan);
        }
    }

    [Fact]
    public void Offers_ACE_and_ZIPX_in_Open_With()
    {
        Assert.Contains(".ace", FileAssociations.Extensions);
        Assert.Contains(".cab", FileAssociations.Extensions);
        Assert.Contains(".zipx", FileAssociations.Extensions);
    }

    [Fact]
    public void The_Open_window_shows_every_kind_of_archive_and_numbered_parts()
    {
        foreach (var ext in FileAssociations.Extensions) Assert.Contains("*" + ext, FileAssociations.OpenPatterns);
        Assert.Contains("*.0??", FileAssociations.OpenPatterns);   // movie.7z.001
        Assert.DoesNotContain("*.*", FileAssociations.OpenPatterns);
    }

    [Fact]
    public void Registered_application_points_at_the_capabilities_key()
    {
        var plan = FileAssociations.Plan(Exe);
        Assert.Contains(new RegistryEntry(FileAssociations.RegisteredApplicationsKey, "Arca", FileAssociations.CapabilitiesKey), plan);
    }

    [Fact]
    public void Writes_only_under_the_current_user_software_key()
    {
        Assert.All(FileAssociations.Plan(Exe), e => Assert.StartsWith(@"Software\", e.Key));
    }

    [Fact]
    public void Explorer_executable_registration_is_per_user_and_removed_with_context_menu_keys()
    {
        Assert.Contains(FileAssociations.ShellExecutableKey, FileAssociations.ContextMenuKeys);
        Assert.All(FileAssociations.ContextMenuKeys, key => Assert.StartsWith(@"Software\", key));
    }
    [Fact]
    public void Drop_handler_is_a_per_user_apartment_server_on_the_types_arca_can_change()
    {
        const string dll = @"C:\Users\me\AppData\Local\Integra\Apps\arca\0.5.0\ArcaShell.dll";
        var plan = FileAssociations.DropHandlerPlan(dll);
        var server = @"Software\Classes\CLSID\" + FileAssociations.DropHandlerClsid + @"\InprocServer32";

        Assert.Contains(new RegistryEntry(server, "", dll), plan);
        Assert.Contains(new RegistryEntry(server, "ThreadingModel", "Apartment"), plan);
        Assert.Contains(new RegistryEntry(FileAssociations.ProgIdKey + @"\shellex\DropHandler", "", FileAssociations.DropHandlerClsid), plan);
        foreach (var ext in new[] { ".zip", ".7z", ".tar" })
            Assert.Contains(new RegistryEntry($@"Software\Classes\SystemFileAssociations\{ext}\shellex\DropHandler", "", FileAssociations.DropHandlerClsid), plan);
        Assert.DoesNotContain(plan, e => e.Key.Contains(@"\.rar\", StringComparison.OrdinalIgnoreCase));
        Assert.All(plan, e => Assert.StartsWith(@"Software\", e.Key));
    }

    [Fact]
    public void Drop_handler_goes_with_the_explorer_menu_but_survives_the_switch_to_the_modern_menu()
    {
        Assert.All(FileAssociations.DropHandlerKeys, key => Assert.Contains(key, FileAssociations.ContextMenuKeys));
        Assert.All(FileAssociations.DropHandlerKeys, key => Assert.DoesNotContain(key, FileAssociations.LegacyContextMenuKeys));
    }

    [Fact]
    public void Drop_types_are_ones_arca_registers()
    {
        Assert.All(FileAssociations.DropExtensions, ext => Assert.Contains(ext, FileAssociations.Extensions));
    }

    [Fact]
    public void Extensions_are_lower_case_and_dotted()
    {
        Assert.All(FileAssociations.Extensions, ext =>
        {
            Assert.StartsWith(".", ext);
            Assert.Equal(ext.ToLowerInvariant(), ext);
        });
        Assert.Equal(FileAssociations.Extensions.Count, FileAssociations.Extensions.Distinct().Count());
    }
}
