using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;

namespace GameTune.App;

/// <summary>
/// Значок в области уведомлений (трее) через Shell_NotifyIcon. Двойной щелчок — открыть окно,
/// правый щелчок — меню. После перезапуска Проводника значок возвращается сам (сообщение TaskbarCreated).
/// </summary>
public sealed class TrayIcon : IDisposable
{
    private const int CallbackMessage = 0x8001; // WM_APP + 1
    private const uint Id = 1;
    private readonly HwndSource _window;
    private readonly uint _taskbarCreated;
    private readonly IntPtr _icon;
    private bool _added;
    private bool _disposed;

    public TrayIcon(string tooltip)
    {
        Tooltip = tooltip;
        // Невидимое окно только для сообщений от значка.
        // Обычное (не message-only) невидимое окно: только такое может стать активным, чтобы меню закрывалось правильно.
        _window = new HwndSource(new HwndSourceParameters("GameTuneTray") { Width = 0, Height = 0, WindowStyle = 0 });
        _window.AddHook(Hook);
        _taskbarCreated = RegisterWindowMessage("TaskbarCreated");
        // Значок берём из самого GameTune.exe — тот же, что на панели задач.
        ExtractIconEx(Environment.ProcessPath ?? "", 0, IntPtr.Zero, out _icon, 1);
        Add();
    }

    public string Tooltip { get; private set; }
    public event EventHandler? Open;
    /// <summary>Пункты меню правого щелчка. Создаются заново при каждом показе, чтобы текст и галочки были актуальны.</summary>
    public Func<IEnumerable<object>>? MenuItems { get; set; }

    public void SetTooltip(string tooltip)
    {
        Tooltip = tooltip;
        if (_added)
            Notify(NimModify, NifTip);
    }

    /// <summary>Всплывающее уведомление Windows рядом со значком.</summary>
    public void ShowBalloon(string title, string text)
    {
        if (!_added)
            return;
        var data = Data(NifInfo);
        data.InfoTitle = title.Length > 63 ? title[..63] : title;
        data.Info = text.Length > 255 ? text[..255] : text;
        data.InfoFlags = 0x4 | 0x20; // NIIF_USER (свой значок) | NIIF_LARGE_ICON
        Shell_NotifyIcon(NimModify, ref data);
    }

    private void Add()
    {
        var data = Data(NifMessage | NifIcon | NifTip);
        _added = Shell_NotifyIcon(NimAdd, ref data);
    }

    private void Notify(uint message, uint flags)
    {
        var data = Data(flags);
        Shell_NotifyIcon(message, ref data);
    }

    private NotifyIconData Data(uint flags) => new()
    {
        Size = (uint)Marshal.SizeOf<NotifyIconData>(),
        Window = _window.Handle,
        Id = Id,
        Flags = flags,
        CallbackMessage = CallbackMessage,
        Icon = _icon,
        Tip = Tooltip.Length > 127 ? Tooltip[..127] : Tooltip,
        BalloonIcon = _icon,
    };

    private IntPtr Hook(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message == _taskbarCreated)
        {
            // Проводник перезапустился (например, после твика) — возвращаем значок.
            _added = false;
            Add();
        }
        else if (message == CallbackMessage)
        {
            switch (lParam.ToInt32() & 0xFFFF)
            {
                case 0x0202: // WM_LBUTTONUP
                case 0x0203: // WM_LBUTTONDBLCLK
                    Open?.Invoke(this, EventArgs.Empty);
                    handled = true;
                    break;
                case 0x0205: // WM_RBUTTONUP
                    ShowMenu();
                    handled = true;
                    break;
            }
        }
        return IntPtr.Zero;
    }

    private void ShowMenu()
    {
        if (MenuItems is null)
            return;
        var menu = new ContextMenu { Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint, StaysOpen = false };
        foreach (var item in MenuItems())
            menu.Items.Add(item);
        // Без этого меню трея не закрывается при щелчке мимо него (известная особенность Windows).
        SetForegroundWindow(_window.Handle);
        menu.IsOpen = true;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        if (_added)
            Notify(NimDelete, 0);
        _window.RemoveHook(Hook);
        _window.Dispose();
        if (_icon != IntPtr.Zero)
            DestroyIcon(_icon);
    }

    private const uint NimAdd = 0, NimModify = 1, NimDelete = 2;
    private const uint NifMessage = 0x1, NifIcon = 0x2, NifTip = 0x4, NifInfo = 0x10;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NotifyIconData
    {
        public uint Size;
        public IntPtr Window;
        public uint Id;
        public uint Flags;
        public uint CallbackMessage;
        public IntPtr Icon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Tip;
        public uint State;
        public uint StateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string Info;
        public uint TimeoutOrVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string InfoTitle;
        public uint InfoFlags;
        public Guid Item;
        public IntPtr BalloonIcon;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern bool Shell_NotifyIcon(uint message, ref NotifyIconData data);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern uint ExtractIconEx(string file, int index, IntPtr large, out IntPtr small, uint count);
    [DllImport("user32.dll")] private static extern bool DestroyIcon(IntPtr icon);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern uint RegisterWindowMessage(string name);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr window);
}
