using System.Runtime.InteropServices;

namespace Arca;

/// <summary>Reports an operation's state on its own Windows taskbar button.</summary>
internal sealed class TaskbarProgress : IDisposable
{
    private readonly IntPtr _window;
    private ITaskbarList3? _taskbar;
    private int _lastPercent = -1;

    public TaskbarProgress(IntPtr window)
    {
        _window = window;
        try
        {
            _taskbar = (ITaskbarList3)new TaskbarList();
            _taskbar.HrInit();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Release();
        }
    }

    public void SetIndeterminate() => SetState(TaskbarProgressState.Indeterminate);
    public void SetPaused() => SetState(TaskbarProgressState.Paused);
    public void SetError() => SetState(TaskbarProgressState.Error);

    public void SetValue(long completed, long total)
    {
        if (_taskbar is null) return;
        if (total <= 0)
        {
            SetIndeterminate();
            return;
        }

        completed = Math.Clamp(completed, 0, total);
        var percent = (int)Math.Clamp(completed * 100.0 / total, 0, 100);
        if (_lastPercent == percent) return;
        try
        {
            _taskbar.SetProgressState(_window, TaskbarProgressState.Normal);
            _taskbar.SetProgressValue(_window, (ulong)completed, (ulong)total);
            _lastPercent = percent;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { Release(); }
    }

    public void Clear()
    {
        if (_taskbar is null) return;
        try { _taskbar.SetProgressState(_window, TaskbarProgressState.NoProgress); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { Release(); }
        _lastPercent = -1;
    }

    private void SetState(TaskbarProgressState state)
    {
        if (_taskbar is null) return;
        try
        {
            _taskbar.SetProgressState(_window, state);
            _lastPercent = -1;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { Release(); }
    }

    private void Release()
    {
        if (_taskbar is not null && Marshal.IsComObject(_taskbar))
        {
            try { Marshal.ReleaseComObject(_taskbar); }
            catch (Exception ex) when (ex is not OutOfMemoryException) { }
        }
        _taskbar = null;
        _lastPercent = -1;
    }

    public void Dispose()
    {
        Clear();
        Release();
    }

    private enum TaskbarProgressState : uint
    {
        NoProgress = 0,
        Indeterminate = 1,
        Normal = 2,
        Error = 4,
        Paused = 8,
    }

    [ComImport]
    [Guid("56FDF344-FD6D-11D0-958A-006097C9A090")]
    [ClassInterface(ClassInterfaceType.None)]
    private class TaskbarList { }

    // ITaskbarList3 inherits the first six methods from ITaskbarList and ITaskbarList2.
    [ComImport]
    [Guid("EA1AFB91-9E28-4B86-90E9-9E9F8A5EEA84")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ITaskbarList3
    {
        void HrInit();
        void AddTab(IntPtr hwnd);
        void DeleteTab(IntPtr hwnd);
        void ActivateTab(IntPtr hwnd);
        void SetActiveAlt(IntPtr hwnd);
        void MarkFullscreenWindow(IntPtr hwnd, [MarshalAs(UnmanagedType.Bool)] bool fullscreen);
        void SetProgressValue(IntPtr hwnd, ulong completed, ulong total);
        void SetProgressState(IntPtr hwnd, TaskbarProgressState state);
    }
}
