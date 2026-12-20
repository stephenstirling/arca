using Arca.Core;
using Xunit;

namespace Arca.Core.Tests;

public class CreatePresetsTests
{
    [Fact]
    public void Email_friendly_is_a_zip_that_can_be_opened_anywhere()
    {
        var (format, level) = CreatePresets.Settings(CreatePreset.EmailFriendly)!.Value;
        Assert.Equal(CreateFormat.Zip, format);
        Assert.NotEqual(PackLevel.Store, level);
    }

    [Fact]
    public void Maximum_compression_is_7z_at_maximum()
    {
        Assert.Equal((CreateFormat.SevenZip, PackLevel.Maximum), CreatePresets.Settings(CreatePreset.MaximumCompression));
    }

    [Fact]
    public void Backup_is_7z_and_is_checked_after_it_is_made()
    {
        Assert.Equal(CreateFormat.SevenZip, CreatePresets.Settings(CreatePreset.Backup)!.Value.Format);
        Assert.True(CreatePresets.TestsAfterCreating(CreatePreset.Backup));
        Assert.False(CreatePresets.TestsAfterCreating(CreatePreset.EmailFriendly));
        Assert.False(CreatePresets.TestsAfterCreating(CreatePreset.Custom));
    }

    [Fact]
    public void Custom_changes_nothing()
    {
        Assert.Null(CreatePresets.Settings(CreatePreset.Custom));
    }

    [Fact]
    public void Every_preset_has_a_name_and_a_hint()
    {
        foreach (var preset in Enum.GetValues<CreatePreset>())
        {
            Assert.False(string.IsNullOrWhiteSpace(CreatePresets.DisplayName(preset)));
            Assert.False(string.IsNullOrWhiteSpace(CreatePresets.Hint(preset)));
        }
    }

    [Fact]
    public void Preset_formats_can_take_a_password_when_wanted()
    {
        // Backup and Maximum compression are 7Z, so a password (which also hides the file names) stays possible.
        Assert.True(ArchiveWriter.SupportsPassword(CreatePresets.Settings(CreatePreset.Backup)!.Value.Format));
        Assert.True(ArchiveWriter.SupportsPassword(CreatePresets.Settings(CreatePreset.MaximumCompression)!.Value.Format));
    }

    [Theory]
    [InlineData(20L * 1024 * 1024, false)]
    [InlineData(20L * 1024 * 1024 + 1, true)]
    [InlineData(1_000, false)]
    public void Email_warns_only_past_20_MB(long size, bool tooBig)
    {
        Assert.Equal(tooBig, CreatePresets.TooBigForEmail(CreatePreset.EmailFriendly, size));
        Assert.False(CreatePresets.TooBigForEmail(CreatePreset.Custom, size));
        Assert.False(CreatePresets.TooBigForEmail(CreatePreset.Backup, size));
    }

    [Theory]
    [InlineData("Photos", "Photos 2026-12-20")]
    [InlineData("Photos 2026-12-20", "Photos 2026-12-20")]
    [InlineData("Photos ", "Photos 2026-12-20")]
    [InlineData("", "2026-12-20")]
    public void Backup_names_get_the_date_once(string stem, string expected)
    {
        Assert.Equal(expected, CreatePresets.WithDate(stem, new DateTime(2026, 12, 20, 9, 30, 0)));
    }
}
