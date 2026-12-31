using System.Diagnostics;
using Arca.Core;
using Xunit;

namespace Arca.Core.Tests;

/// <summary>
/// Pictures from archives are opened by a helper process Arca doesn't trust. These run a stand-in helper that misbehaves
/// on purpose (tests/Arca.FakePictureHelper). Like the helper itself, they only do anything on Windows.
/// </summary>
public class PictureDecoderTests
{
    private static readonly string Fake = Path.Combine(AppContext.BaseDirectory, "Arca.FakePictureHelper.exe");

    private static PictureDecoder Decoder(double seconds = 10, long memory = 256L << 20) => new(Fake, new PictureLimits
    {
        MaxMemory = memory, MaxTime = TimeSpan.FromSeconds(seconds), MaxSideTime = TimeSpan.FromSeconds(seconds),
    });

    private static Task<DecodedPicture> Ask(PictureDecoder decoder, char what, bool shown = false, CancellationToken cancel = default) =>
        decoder.DecodeAsync(() => [(byte)what], 100, 100, shown ? PictureUse.Shown : PictureUse.Side, cancel);

    [Theory]
    [InlineData('d', PictureStatus.Unreadable)]
    [InlineData('c', PictureStatus.Unreadable)]
    [InlineData('l', PictureStatus.Unreadable)]
    [InlineData('n', PictureStatus.Unreadable)]
    [InlineData('h', PictureStatus.TooDemanding)]
    [InlineData('m', PictureStatus.TooDemanding)]
    public async Task ABadPictureIsRefusedAndTheOthersCarryOn(char bad, PictureStatus expected)
    {
        if (!OperatingSystem.IsWindows()) return;
        using var decoder = Decoder(seconds: bad == 'h' ? 1 : 10);
        var before = Ask(decoder, 'g');
        var refused = Ask(decoder, bad);
        var after = Ask(decoder, 'g');

        Assert.Equal(PictureStatus.Ok, (await before).Status);
        Assert.Equal(expected, (await refused).Status);
        Assert.Equal(PictureStatus.Ok, (await after).Status);
    }

    [Fact]
    public async Task ClosingTheHelperWhileItWorksCostsOnlyThatPicture()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var decoder = Decoder(seconds: 30);
        await Ask(decoder, 'g');
        var working = Ask(decoder, 'h');
        using (var helper = Process.GetProcessById(decoder.HelperId!.Value)) helper.Kill();

        Assert.Equal(PictureStatus.Unreadable, (await working).Status);
        Assert.Equal(PictureStatus.Ok, (await Ask(decoder, 'g')).Status);
    }

    [Fact]
    public async Task ThePictureBeingShownGoesBeforeWaitingSidePictures()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var decoder = Decoder();
        var order = new List<int>();
        Task Note(int which, bool shown) => decoder.DecodeAsync(() => { lock (order) order.Add(which); return [(byte)'g']; }, 100, 100, shown ? PictureUse.Shown : PictureUse.Side);
        await Task.WhenAll(Note(1, false), Note(2, false), Note(3, true));   // all queued while the helper is still starting

        Assert.Equal([3, 1, 2], order);
    }

    [Fact]
    public async Task MovingOnDropsWaitingPicturesWithoutReadingThem()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var decoder = Decoder(seconds: 30);
        using var gone = new CancellationTokenSource();
        bool read = false;
        var working = Ask(decoder, 'h', shown: true, gone.Token);
        var waiting = decoder.DecodeAsync(() => { read = true; return [(byte)'g']; }, 100, 100, PictureUse.Side, gone.Token);
        gone.CancelAfter(500);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => working);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        Assert.False(read);
        Assert.Equal(PictureStatus.Ok, (await Ask(decoder, 'g')).Status);
    }

    [Fact]
    public async Task TheHelperEndsWithItsOwner()
    {
        if (!OperatingSystem.IsWindows()) return;
        var decoder = Decoder(seconds: 30);
        await Ask(decoder, 'g');
        using var helper = Process.GetProcessById(decoder.HelperId!.Value);
        var working = Ask(decoder, 'h');
        decoder.Dispose();

        Assert.True(helper.WaitForExit(5000));
        await working.WaitAsync(TimeSpan.FromSeconds(5)).ContinueWith(_ => { });
        Assert.True(working.IsCompleted);
        Assert.Equal(PictureStatus.Unavailable, (await Ask(decoder, 'g')).Status);
    }

    [Fact]
    public async Task WithoutAHelperNothingIsOpened()
    {
        using var missing = new PictureDecoder(Path.Combine(AppContext.BaseDirectory, "no-such-helper.exe"));
        Assert.Equal(PictureStatus.Unavailable, (await Ask(missing, 'g')).Status);
        if (!OperatingSystem.IsWindows()) return;
        using var ends = new PictureDecoder(Path.Combine(AppContext.BaseDirectory, "7-Zip", "7za.exe"));
        Assert.Equal(PictureStatus.Unavailable, (await Ask(ends, 'g')).Status);
    }
}
