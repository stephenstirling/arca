using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using Arca.Core;
using Windows.Graphics.Imaging;

namespace Arca;

/// <summary>
/// The other end of <see cref="PictureDecoder"/>: Arca.exe started with <see cref="PictureDecoder.Switch"/>. It has no
/// window, reads pictures from the pipe one at a time, lets Windows decode them, and sends back pixels. Its limits are
/// set from outside by the Arca that started it.
/// </summary>
internal static class PictureHelper
{
    private const int LargestSide = 65_535;
    private const long MostPixels = 500_000_000;
    private const int LargestThumbnailSide = 30_000;
    private const long MostThumbnailPixels = 100_000_000;
    private const int MostMovingPixels = 4_000_000;   // a bigger moving picture is shown still

    private static MovingPicture? _moving;

    public static int Run(string pipeName)
    {
        // A picture that crashes a decoder must not bring up a Windows error box, or leave a crash dump with the picture in it.
        SetErrorMode(0x0001 | 0x0002 | 0x8000);
        try
        {
            using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.CurrentUserOnly);
            pipe.Connect(10_000);
            Task.Run(() => ServeAsync(pipe)).GetAwaiter().GetResult();
            return 0;
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or UnauthorizedAccessException)
        {
            return 1;   // Arca has gone
        }
    }

    private static async Task ServeAsync(Stream pipe)
    {
        await WarmUpAsync();
        var head = new byte[PictureDecoder.RequestHeader];
        bool inBackground = false;
        while (true)
        {
            pipe.ReadExactly(head);
            var kind = (PictureDecoder.Request)BinaryPrimitives.ReadInt32LittleEndian(head);
            int boxWidth = BinaryPrimitives.ReadInt32LittleEndian(head.AsSpan(4)), boxHeight = BinaryPrimitives.ReadInt32LittleEndian(head.AsSpan(8));
            var file = new byte[BinaryPrimitives.ReadInt32LittleEndian(head.AsSpan(12))];
            pipe.ReadExactly(file);

            // Thumbnails are made in the background, so they give way to whatever else the PC is doing.
            bool background = kind == PictureDecoder.Request.Thumbnail;
            if (background != inBackground)
            {
                inBackground = background;
                using var self = Process.GetCurrentProcess();
                try { self.PriorityClass = background ? ProcessPriorityClass.BelowNormal : ProcessPriorityClass.Normal; }
                catch (Win32Exception) { }
            }

            DecodedPicture answer;
            try
            {
                answer = kind == PictureDecoder.Request.NextFrame
                    ? _moving is null ? new DecodedPicture(PictureStatus.Unreadable) : await _moving.NextAsync()
                    : await DecodeAsync(file, boxWidth, boxHeight, moving: kind == PictureDecoder.Request.Moving, thumbnail: kind == PictureDecoder.Request.Thumbnail);
            }
            catch (Exception ex)
            {
                const int outOfMemory = unchecked((int)0x8007000E);
                answer = new DecodedPicture(ex is OutOfMemoryException || ex.HResult == outOfMemory ? PictureStatus.TooDemanding : PictureStatus.Unreadable);
            }
            Send(pipe, answer);
        }
    }

    private static void Send(Stream pipe, DecodedPicture answer)
    {
        var head = new byte[PictureDecoder.AnswerHeader];
        int[] fields = [(int)answer.Status, answer.Width, answer.Height, answer.NextFrameMs, answer.Pixels?.Length ?? 0];
        for (int i = 0; i < fields.Length; i++) BinaryPrimitives.WriteInt32LittleEndian(head.AsSpan(i * 4), fields[i]);
        pipe.Write(head);
        if (answer.Pixels is not null) pipe.Write(answer.Pixels);
    }

    /// <summary>Decodes a one-pixel picture, so that Windows' imaging parts are loaded before the first real one arrives.</summary>
    private static async Task WarmUpAsync()
    {
        byte[] dot =
        [
            0x42, 0x4D, 58, 0, 0, 0, 0, 0, 0, 0, 54, 0, 0, 0, 40, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0, 1, 0, 24, 0,
            0, 0, 0, 0, 4, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
        ];
        try { await DecodeAsync(dot, 16, 16, moving: false); }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or ArgumentException) { }
    }

    private static async Task<DecodedPicture> DecodeAsync(byte[] file, int boxWidth, int boxHeight, bool moving, bool thumbnail = false)
    {
        if (moving) _moving = null;
        using var stream = new MemoryStream(file, writable: false).AsRandomAccessStream();
        var decoder = await BitmapDecoder.CreateAsync(stream);
        long width = decoder.PixelWidth, height = decoder.PixelHeight;
        if (width > LargestSide || height > LargestSide || width * height > MostPixels) return new DecodedPicture(PictureStatus.TooDemanding);
        if (thumbnail && (width > LargestThumbnailSide || height > LargestThumbnailSide || width * height > MostThumbnailPixels)) return new DecodedPicture(PictureStatus.TooDemanding);

        if (moving && decoder.FrameCount > 1 && decoder.DecoderInformation.CodecId == BitmapDecoder.GifDecoderId
            && await MovingPicture.OpenAsync(file) is { } animation)
        {
            _moving = animation;
            return await animation.NextAsync();
        }

        // A photo stored on its side is turned after it is scaled, so the box has to be on its side too.
        if (decoder.OrientedPixelWidth != decoder.PixelWidth) (boxWidth, boxHeight) = (boxHeight, boxWidth);
        var transform = new BitmapTransform { InterpolationMode = BitmapInterpolationMode.Fant };
        if (ImagePreviewPlan.Fit((int)width, (int)height, boxWidth, boxHeight) is var (scaledWidth, scaledHeight) && scaledWidth != width)
            (transform.ScaledWidth, transform.ScaledHeight) = ((uint)scaledWidth, (uint)scaledHeight);
        using var bitmap = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, transform,
            ExifOrientationMode.RespectExifOrientation, ColorManagementMode.ColorManageToSRgb);
        var pixels = new byte[bitmap.PixelWidth * bitmap.PixelHeight * 4];
        bitmap.CopyToBuffer(pixels.AsBuffer());
        return new DecodedPicture(PictureStatus.Ok, bitmap.PixelWidth, bitmap.PixelHeight, pixels);
    }

    /// <summary>An animated GIF, put together one frame at a time.</summary>
    private sealed class MovingPicture
    {
        private readonly BitmapDecoder _decoder;
        private readonly int _width, _height;
        private readonly byte[] _canvas;
        private uint _next;
        private (int Left, int Top, int Width, int Height, int Disposal) _last;
        private byte[]? _before;

        private MovingPicture(BitmapDecoder decoder, int width, int height) =>
            (_decoder, _width, _height, _canvas) = (decoder, width, height, new byte[width * height * 4]);

        public static async Task<MovingPicture?> OpenAsync(byte[] file)
        {
            var decoder = await BitmapDecoder.CreateAsync(new MemoryStream(file, writable: false).AsRandomAccessStream());
            var screen = await decoder.BitmapContainerProperties.GetPropertiesAsync(["/logscrdesc/Width", "/logscrdesc/Height"]);
            int width = Number(screen, "/logscrdesc/Width"), height = Number(screen, "/logscrdesc/Height");
            bool fits = width > 0 && height > 0 && Math.Max(width, height) <= PictureDecoder.LargestAnswer && (long)width * height <= MostMovingPixels;
            return fits ? new MovingPicture(decoder, width, height) : null;
        }

        public async Task<DecodedPicture> NextAsync()
        {
            if (_next == 0) Array.Clear(_canvas);
            else if (_last.Disposal == 2) ClearLast();
            else if (_last.Disposal == 3 && _before is not null) _before.CopyTo(_canvas, 0);

            var frame = await _decoder.GetFrameAsync(_next);
            var about = await frame.BitmapProperties.GetPropertiesAsync(["/imgdesc/Left", "/imgdesc/Top", "/grctlext/Delay", "/grctlext/Disposal"]);
            int left = Number(about, "/imgdesc/Left"), top = Number(about, "/imgdesc/Top"), delay = Number(about, "/grctlext/Delay") * 10;
            int width = (int)frame.PixelWidth, height = (int)frame.PixelHeight;
            if ((long)width * height > MostMovingPixels) return new DecodedPicture(PictureStatus.TooDemanding);
            _last = (left, top, width, height, Number(about, "/grctlext/Disposal"));
            if (_last.Disposal == 3) _before = (byte[])_canvas.Clone();

            var data = await frame.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, new BitmapTransform(),
                ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.DoNotColorManage);
            var pixels = data.DetachPixelData();
            for (int y = 0; y < height && top + y < _height; y++)
                for (int x = 0; x < width && left + x < _width; x++)
                {
                    int from = (y * width + x) * 4;
                    if (pixels[from + 3] != 0) pixels.AsSpan(from, 4).CopyTo(_canvas.AsSpan(((top + y) * _width + left + x) * 4));
                }

            _next = (_next + 1) % _decoder.FrameCount;
            // Like browsers, treat "no delay" as a tenth of a second.
            return new DecodedPicture(PictureStatus.Ok, _width, _height, _canvas, delay < 20 ? 100 : delay);
        }

        private void ClearLast()
        {
            int from = Math.Min(_last.Left, _width), width = Math.Min(_last.Width, _width - from);
            for (int y = _last.Top; y < Math.Min(_last.Top + _last.Height, _height); y++)
                Array.Clear(_canvas, (y * _width + from) * 4, width * 4);
        }

        private static int Number(BitmapPropertySet set, string name) =>
            set.TryGetValue(name, out var found) ? Convert.ToInt32(found.Value) : 0;
    }

    [DllImport("kernel32.dll")] private static extern uint SetErrorMode(uint mode);
}
