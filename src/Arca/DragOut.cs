using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;
using Arca.Core;
using IDataObject = System.Runtime.InteropServices.ComTypes.IDataObject;

namespace Arca;

/// <summary>
/// Dragging files out with the mouse, through Windows' own drag and drop rather than WinUI's. WinUI's asks for the
/// files as soon as the pointer enters a folder, gives up on them after six minutes, and never says when Windows has finished copying.
/// </summary>
internal static class DragOut
{
    /// <summary>False for touch and pen, which Windows' own drag and drop doesn't follow.</summary>
    public static bool MouseButtonDown => (GetAsyncKeyState(1) | GetAsyncKeyState(2)) < 0;

    /// <summary>
    /// Drags until the button is released or Esc is pressed. Returns whether the files were handed to what was under the pointer.
    /// On a thread of its own: while another program takes the files, this waits, and Arca's window has to stay alive.
    /// </summary>
    public static Task<bool> RunAsync(Files files, Source source, (IntPtr Bitmap, int Width, int Height) picture)
    {
        var result = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            OleInitialize(IntPtr.Zero);
            using var over = new CancellationTokenSource();
            try
            {
                ShowPicture(files, picture);
                PassMouseAlong(GetCurrentThreadId(), over.Token);
                bool accepted = SHDoDragDrop(IntPtr.Zero, files, source, 1 /* copy */, out var effect) == Dropped && effect != 0;
                over.Cancel();
                result.SetResult(accepted);
                if (files.CopiesLater) PumpUntil(files.Finished);   // File Explorer still talks to this thread while it copies
            }
            catch (Exception ex) when (ex is not OutOfMemoryException) { result.TrySetException(ex); }
            finally
            {
                over.Cancel();
                OleUninitialize();
            }
        }) { IsBackground = true, Name = "Drag out" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return result.Task;
    }

    /// <summary>The picture that follows the pointer. Without one Windows shows an empty square.</summary>
    private static void ShowPicture(Files files, (IntPtr Bitmap, int Width, int Height) picture)
    {
        if (picture.Bitmap == IntPtr.Zero) return;
        var image = new DragImage { Width = picture.Width, Height = picture.Height, X = picture.Width / 2, Y = picture.Height / 2, Bitmap = picture.Bitmap, NoColor = 0xFFFFFFFF };
        // Windows keeps the bitmap when this succeeds.
        if (((IDragSourceHelper)new DragDropHelper()).InitializeFromBitmap(ref image, files) != Ok) DeleteObject(picture.Bitmap);
    }

    /// <summary>
    /// WinUI keeps the mouse's messages to itself, and Windows' drag and drop waits for them for ever. So its window, the one
    /// that holds the mouse during a drag, is told where the pointer is, and when the button goes up or Esc is pressed.
    /// </summary>
    private static void PassMouseAlong(uint thread, CancellationToken over) => new Thread(() =>
    {
        while (!over.IsCancellationRequested)
        {
            var state = new ThreadWindows { Size = Marshal.SizeOf<ThreadWindows>() };
            if (GetGUIThreadInfo(thread, ref state) && state.Capture != IntPtr.Zero && GetCursorPos(out var at))
            {
                ScreenToClient(state.Capture, ref at);
                var where = (IntPtr)((at.Y & 0xFFFF) << 16 | at.X & 0xFFFF);
                if (GetAsyncKeyState(0x1B /* Esc */) < 0) PostMessageW(state.Capture, 0x0100 /* key down */, 0x1B, 0);
                else if (MouseButtonDown) PostMessageW(state.Capture, 0x0200 /* mouse moved */, 1, where);
                else PostMessageW(state.Capture, 0x0202 /* button up */, 0, where);
            }
            Thread.Sleep(15);
        }
    }) { IsBackground = true, Name = "Mouse during a drag" }.Start();

    private const int Ok = 0, Dropped = 0x00040100, Canceled = 0x00040101, DefaultCursors = 0x00040102;
    private const int NotImplemented = unchecked((int)0x80004001), NoSuchFormat = unchecked((int)0x80040064), NotNow = unchecked((int)0x8000000A),
        Aborted = unchecked((int)0x80004004), NoAdvise = unchecked((int)0x80040003), SameFormat = 0x00040130;

    /// <summary>Notices the drop, and decides who writes the files.</summary>
    /// <param name="takeOver">Given the place of the drop: true when Arca puts the files there itself, and Windows need not do anything.</param>
    [ComVisible(true), ClassInterface(ClassInterfaceType.None)]
    public sealed class Source(Func<DropSpot, bool> takeOver) : IDropSource
    {
        public int QueryContinueDrag(bool escape, int keys)
        {
            if (escape) return Canceled;
            if ((keys & 3) != 0) return Ok;   // the button is still down
            GetCursorPos(out var point);
            var spot = DropTargetFinder.At(point);
            return spot.IsArca || takeOver(spot) ? Canceled : Dropped;
        }

        public int GiveFeedback(int effect) => DefaultCursors;
    }

    /// <summary>
    /// The dragged files as Windows sees them. Nothing is unpacked until they are dropped; until then other programs are only told
    /// which files will come, and File Explorer, which doesn't need to know, nothing.
    /// </summary>
    /// <param name="promised">Where the files will be.</param>
    /// <param name="unpack">Called when they are needed, once; returns them, or null when that failed or was canceled.</param>
    [ComVisible(true), ClassInterface(ClassInterfaceType.None)]
    public sealed class Files(IReadOnlyList<string> promised, Func<IReadOnlyList<string>?> unpack) : IDataObject, IDataObjectAsyncCapability
    {
        private const short FileDrop = 15;
        private static readonly short Performed = (short)RegisterClipboardFormatW("Performed DropEffect");
        private readonly Dictionary<short, STGMEDIUM> _extras = new();   // the drag picture and the like, which Windows keeps here
        private readonly TaskCompletionSource _finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly object _unpacking = new();
        private IReadOnlyList<string>? _files;

        /// <summary>The files were asked for after the drop.</summary>
        public bool Asked { get; private set; }

        /// <summary>Windows finished, and reported that nothing was copied.</summary>
        public bool CopiedNothing { get; private set; }

        /// <summary>Set once the button is released.</summary>
        public DropSpot? Spot { get; set; }

        /// <summary>Windows is copying by itself, and <see cref="Finished"/> will say when it is done.</summary>
        public bool CopiesLater { get; private set; }

        public Task Finished => _finished.Task;

        public void GetData(ref FORMATETC format, out STGMEDIUM medium)
        {
            medium = default;
            lock (_extras)   // other programs ask on threads of their own
            {
                if (_extras.TryGetValue(format.cfFormat, out var extra))
                {
                    Marshal.ThrowExceptionForHR(CopyStgMedium(ref extra, out medium));
                    return;
                }
            }
            if (format.cfFormat != FileDrop || (format.tymed & TYMED.TYMED_HGLOBAL) == 0) throw Error(NoSuchFormat);

            IReadOnlyList<string> files;
            if (Spot is null)
            {
                GetCursorPos(out var point);
                if (DropTargetFinder.OwnerOf(point) is var owner && (owner == 0 || DropTargetFinder.IsExplorer(owner))) throw Error(NotNow);
                files = promised;
            }
            else
            {
                lock (_unpacking)
                {
                    if (!Asked)
                    {
                        Asked = true;
                        _files = unpack();
                    }
                }
                files = _files ?? throw Error(Aborted);
            }
            medium.tymed = TYMED.TYMED_HGLOBAL;
            medium.unionmember = FileList(files);
        }

        public int QueryGetData(ref FORMATETC format)
        {
            if (format.cfFormat == FileDrop && (format.tymed & TYMED.TYMED_HGLOBAL) != 0) return Ok;
            lock (_extras) return _extras.ContainsKey(format.cfFormat) ? Ok : NoSuchFormat;
        }

        public void SetData(ref FORMATETC format, ref STGMEDIUM medium, bool release)
        {
            // File Explorer reports here when its own copying is done.
            if (format.cfFormat == Performed)
            {
                if (medium.tymed == TYMED.TYMED_HGLOBAL)
                {
                    CopiedNothing = Marshal.ReadInt32(GlobalLock(medium.unionmember)) == 0;
                    GlobalUnlock(medium.unionmember);
                }
                _finished.TrySetResult();
            }
            var kept = medium;
            if (!release) Marshal.ThrowExceptionForHR(CopyStgMedium(ref medium, out kept));
            lock (_extras)
            {
                if (_extras.Remove(format.cfFormat, out var old)) ReleaseStgMedium(ref old);
                _extras[format.cfFormat] = kept;
            }
        }

        public IEnumFORMATETC EnumFormatEtc(DATADIR direction)
        {
            if (direction != DATADIR.DATADIR_GET) throw Error(NotImplemented);
            FORMATETC[] formats;
            lock (_extras)
                formats = _extras.Select(e => (e.Key, e.Value.tymed)).Prepend((FileDrop, TYMED.TYMED_HGLOBAL))
                    .Select(f => new FORMATETC { cfFormat = f.Item1, dwAspect = DVASPECT.DVASPECT_CONTENT, lindex = -1, tymed = f.Item2 }).ToArray();
            Marshal.ThrowExceptionForHR(SHCreateStdEnumFmtEtc((uint)formats.Length, formats, out var list));
            return list;
        }

        public void GetDataHere(ref FORMATETC format, ref STGMEDIUM medium) => throw Error(NotImplemented);
        public int GetCanonicalFormatEtc(ref FORMATETC formatIn, out FORMATETC formatOut) { formatOut = formatIn; return SameFormat; }
        public int DAdvise(ref FORMATETC format, ADVF advf, IAdviseSink sink, out int connection) { connection = 0; return NoAdvise; }
        public void DUnadvise(int connection) => throw Error(NoAdvise);
        public int EnumDAdvise(out IEnumSTATDATA? list) { list = null; return NoAdvise; }

        public void SetAsyncMode(int on) { }
        public void GetAsyncMode(out int on) => on = 1;
        public void StartOperation(IntPtr context) => CopiesLater = true;
        public void InOperation(out int busy) => busy = CopiesLater && !_finished.Task.IsCompleted ? 1 : 0;
        public void EndOperation(int result, IntPtr context, uint effects) => _finished.TrySetResult();

        private static Exception Error(int code) => Marshal.GetExceptionForHR(code)!;

        /// <summary>The list in the form Windows calls CF_HDROP: a small header, then the paths, each ending in a zero, and one more zero.</summary>
        private static IntPtr FileList(IReadOnlyList<string> files)
        {
            var header = new byte[20];
            header[0] = 20;   // where the paths start
            header[16] = 1;   // they are Unicode
            byte[] all = [.. header, .. Encoding.Unicode.GetBytes(string.Concat(files.Select(f => f + "\0")) + "\0")];
            var memory = GlobalAlloc(0x0002 /* movable */, all.Length);
            if (memory == IntPtr.Zero) throw new OutOfMemoryException();
            Marshal.Copy(all, 0, GlobalLock(memory), all.Length);
            GlobalUnlock(memory);
            return memory;
        }
    }

    /// <summary>Waits for <paramref name="task"/> while answering other programs.</summary>
    private static void PumpUntil(Task task)
    {
        while (!task.IsCompleted)
        {
            MsgWaitForMultipleObjectsEx(0, IntPtr.Zero, 50, 0x04FF /* any input */, 0x0004 /* also input seen before */);
            while (!task.IsCompleted && PeekMessageW(out var message, IntPtr.Zero, 0, 0, 1 /* take it */))
            {
                TranslateMessage(ref message);
                DispatchMessageW(ref message);
            }
        }
    }

    /// <summary>Bytes a program has written since it started, or null when Windows won't say. Shows how far File Explorer's copying is.</summary>
    public static long? WrittenBy(uint process)
    {
        var handle = OpenProcess(0x1000 /* only basic information */, false, process);
        if (handle == IntPtr.Zero) return null;
        try { return GetProcessIoCounters(handle, out var io) ? (long)io.Written : null; }
        finally { CloseHandle(handle); }
    }

    [ComImport, Guid("00000121-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IDropSource
    {
        [PreserveSig] int QueryContinueDrag([MarshalAs(UnmanagedType.Bool)] bool escape, int keys);
        [PreserveSig] int GiveFeedback(int effect);
    }

    [ComImport, Guid("3D8B0590-F691-11D2-8EA9-006097DF5BD4"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IDataObjectAsyncCapability
    {
        void SetAsyncMode(int on);
        void GetAsyncMode(out int on);
        void StartOperation(IntPtr context);
        void InOperation(out int busy);
        void EndOperation(int result, IntPtr context, uint effects);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Message { public IntPtr Window; public uint Id; public IntPtr W, L; public uint Time; public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct ThreadWindows { public int Size, Flags; public IntPtr Active, Focus, Capture, Menu, Move, Caret; public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct DragImage { public int Width, Height, X, Y; public IntPtr Bitmap; public uint NoColor; }

    [ComImport, Guid("4657278A-411B-11D2-839A-00C04FD918D0")]
    private class DragDropHelper;

    [ComImport, Guid("DE5BF786-477A-11D2-839D-00C04FD918D0"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDragSourceHelper
    {
        [PreserveSig] int InitializeFromBitmap(ref DragImage image, IDataObject data);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters { public ulong Reads, Writes, Others, Read, Written, Other; }

    [DllImport("ole32.dll")] private static extern int OleInitialize(IntPtr reserved);
    [DllImport("ole32.dll")] private static extern void OleUninitialize();
    [DllImport("ole32.dll")] private static extern void ReleaseStgMedium(ref STGMEDIUM medium);
    [DllImport("urlmon.dll")] private static extern int CopyStgMedium(ref STGMEDIUM from, out STGMEDIUM to);
    [DllImport("shell32.dll")] private static extern int SHDoDragDrop(IntPtr window, IDataObject data, IDropSource source, uint allowed, out uint effect);
    [DllImport("shell32.dll")] private static extern int SHCreateStdEnumFmtEtc(uint count, FORMATETC[] formats, out IEnumFORMATETC list);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern uint RegisterClipboardFormatW(string name);
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out DropTargetFinder.Point point);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr item);
    [DllImport("user32.dll")] private static extern bool ScreenToClient(IntPtr window, ref DropTargetFinder.Point point);
    [DllImport("user32.dll")] private static extern bool GetGUIThreadInfo(uint thread, ref ThreadWindows state);
    [DllImport("user32.dll")] private static extern bool PostMessageW(IntPtr window, uint message, IntPtr w, IntPtr l);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] private static extern uint MsgWaitForMultipleObjectsEx(uint count, IntPtr handles, uint ms, uint wake, uint flags);
    [DllImport("user32.dll")] private static extern bool PeekMessageW(out Message message, IntPtr window, uint first, uint last, uint remove);
    [DllImport("user32.dll")] private static extern bool TranslateMessage(ref Message message);
    [DllImport("user32.dll")] private static extern IntPtr DispatchMessageW(ref Message message);
    [DllImport("kernel32.dll")] private static extern IntPtr GlobalAlloc(uint flags, nint bytes);
    [DllImport("kernel32.dll")] private static extern IntPtr GlobalLock(IntPtr memory);
    [DllImport("kernel32.dll")] private static extern bool GlobalUnlock(IntPtr memory);
    [DllImport("kernel32.dll")] private static extern IntPtr OpenProcess(uint access, bool inherit, uint process);
    [DllImport("kernel32.dll")] private static extern bool GetProcessIoCounters(IntPtr process, out IoCounters counters);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr handle);
}
