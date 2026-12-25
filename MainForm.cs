using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Linq;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using SharpGen.Runtime;

namespace DisplayCapture;

internal sealed class MainForm : Form
{
    private const int WmSizing = 0x0214;
    private const int SizingLeft = 1;
    private const int SizingRight = 2;
    private const int SizingTop = 3;
    private const int SizingTopLeft = 4;
    private const int SizingTopRight = 5;
    private const int SizingBottom = 6;
    private const int SizingBottomLeft = 7;
    private const int SizingBottomRight = 8;
    private const int WmNcHitTest = 0x0084;
    private const int WmNcLButtonDown = 0x00A1;
    private const int HtCaption = 2;
    private const int HtLeft = 10;
    private const int HtRight = 11;
    private const int HtTop = 12;
    private const int HtTopLeft = 13;
    private const int HtTopRight = 14;
    private const int HtBottom = 15;
    private const int HtBottomLeft = 16;
    private const int HtBottomRight = 17;
    private const int ResizeBorder = 8;

    private readonly ComboBox displaySelector = new();
    private readonly Button refreshButton = new();
    private readonly Button startButton = new();
    private readonly Button stopButton = new();
    private readonly Button closeButton = new();
    private readonly CheckBox alwaysOnTopToggle = new();
    private readonly PictureBox preview = new();
    private readonly Label statusLabel = new();
    private readonly System.Windows.Forms.Timer autoHideTimer = new();
    private readonly Stopwatch fpsClock = new();
    private readonly FlowLayoutPanel toolbar;
    private readonly IMessageFilter previewWheelFilter;
    private readonly object pendingFrameLock = new();
    private readonly ConcurrentQueue<Bitmap> reusableFrames = new();
    private CancellationTokenSource? captureCancellation;
    private Thread? captureThread;
    private Bitmap? pendingFrame;
    private string? captureFailure;
    private string? captureFailureDetails;
    private DateTime? pointerOutsideSince;
    private Point dragOrigin;
    private Rectangle restoreBounds;
    private string? preferredDeviceName;
    private string? settingsWarning;
    private bool chromeHidden;
    private bool dragPending;
    private bool isFullscreen;
    private bool skipCloseConfirmation;
    private bool isCapturing;
    private int framesSinceUpdate;
    private int frameDispatchPending;

    public MainForm()
    {
        Text = "显示器采集";
        Size = new Size(1100, 700);
        MinimumSize = new Size(800, 500);
        FormBorderStyle = FormBorderStyle.None;
        MaximizeBox = false;
        KeyPreview = true;
        StartPosition = FormStartPosition.CenterScreen;
        KeyDown += (_, eventArgs) =>
        {
            if (eventArgs.KeyCode == Keys.Escape && isFullscreen)
            {
                ToggleFullscreen();
                eventArgs.Handled = true;
            }
        };

        displaySelector.DropDownStyle = ComboBoxStyle.DropDownList;
        displaySelector.Width = 360;
        displaySelector.SelectedIndexChanged += (_, _) =>
        {
            if (!isCapturing && displaySelector.SelectedItem is DisplayOption option)
            {
                FitWindowToDisplay(option.Screen);
            }
        };

        refreshButton.Text = "刷新显示器";
        refreshButton.AutoSize = true;
        refreshButton.Click += (_, _) => RefreshDisplays();

        startButton.Text = "开始采集";
        startButton.AutoSize = true;
        startButton.Click += (_, _) => StartCapture();

        stopButton.Text = "停止采集";
        stopButton.AutoSize = true;
        stopButton.Enabled = false;
        stopButton.Click += (_, _) => StopCapture();

        closeButton.Text = "关闭";
        closeButton.AutoSize = true;
        closeButton.Click += (_, _) => Close();

        alwaysOnTopToggle.AutoSize = true;
        alwaysOnTopToggle.Text = "窗口置顶";
        alwaysOnTopToggle.Padding = new Padding(4, 7, 4, 0);
        alwaysOnTopToggle.CheckedChanged += (_, _) => TopMost = alwaysOnTopToggle.Checked;

        statusLabel.AutoSize = true;
        statusLabel.Text = "请选择显示器并开始采集";
        statusLabel.Padding = new Padding(8, 7, 0, 0);

        toolbar = new FlowLayoutPanel
        {
            Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right,
            Location = Point.Empty,
            AutoSize = false,
            Height = 48,
            Width = ClientSize.Width,
            Padding = new Padding(8),
            WrapContents = false
        };
        toolbar.Controls.AddRange(new Control[]
        {
            displaySelector,
            refreshButton,
            startButton,
            stopButton,
            alwaysOnTopToggle,
            closeButton,
            statusLabel
        });

        preview.Dock = DockStyle.Fill;
        preview.BackColor = Color.Black;
        preview.SizeMode = PictureBoxSizeMode.Zoom;
        preview.MouseDown += (_, eventArgs) =>
        {
            if (eventArgs.Button == MouseButtons.Left)
            {
                dragOrigin = Cursor.Position;
                dragPending = true;
            }
        };
        preview.MouseMove += (_, eventArgs) =>
        {
            if (!dragPending || (eventArgs.Button & MouseButtons.Left) == 0 || isFullscreen)
            {
                return;
            }

            var currentPosition = Cursor.Position;
            var dragBounds = new Rectangle(
                dragOrigin.X - SystemInformation.DragSize.Width / 2,
                dragOrigin.Y - SystemInformation.DragSize.Height / 2,
                SystemInformation.DragSize.Width,
                SystemInformation.DragSize.Height);
            if (dragBounds.Contains(currentPosition))
            {
                return;
            }

            dragPending = false;
            ReleaseCapture();
            SendMessage(Handle, WmNcLButtonDown, new IntPtr(HtCaption), IntPtr.Zero);
        };
        preview.MouseUp += (_, eventArgs) =>
        {
            if (eventArgs.Button == MouseButtons.Left)
            {
                dragPending = false;
            }
        };
        preview.MouseDoubleClick += (_, eventArgs) =>
        {
            if (eventArgs.Button == MouseButtons.Left)
            {
                dragPending = false;
                ToggleFullscreen();
            }
        };

        Controls.Add(preview);
        Controls.Add(toolbar);
        toolbar.BringToFront();
        Resize += (_, _) => toolbar.Width = ClientSize.Width;
        previewWheelFilter = new PreviewWheelFilter(this);
        Application.AddMessageFilter(previewWheelFilter);
        autoHideTimer.Interval = 100;
        autoHideTimer.Tick += (_, _) => UpdateChromeVisibility();
        FormClosed += (_, _) =>
        {
            autoHideTimer.Dispose();
            Application.RemoveMessageFilter(previewWheelFilter);
        };

        try
        {
            preferredDeviceName = ReadLastDisplayName();
            skipCloseConfirmation = ReadSkipCloseConfirmation();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            settingsWarning = $"无法读取上次使用的显示器：{exception.Message}";
        }

        FormClosing += HandleFormClosing;

        RefreshDisplays();
        if (settingsWarning is not null)
        {
            statusLabel.Text = settingsWarning;
        }

        autoHideTimer.Start();
    }

    protected override void WndProc(ref Message message)
    {
        if (message.Msg == WmNcHitTest)
        {
            if (isFullscreen)
            {
                base.WndProc(ref message);
                return;
            }

            var screenX = unchecked((short)(long)message.LParam);
            var screenY = unchecked((short)((long)message.LParam >> 16));
            var clientPoint = PointToClient(new Point(screenX, screenY));
            var onLeft = clientPoint.X < ResizeBorder;
            var onRight = clientPoint.X >= ClientSize.Width - ResizeBorder;
            var onTop = clientPoint.Y < ResizeBorder;
            var onBottom = clientPoint.Y >= ClientSize.Height - ResizeBorder;

            var hitTest = (onLeft, onRight, onTop, onBottom) switch
            {
                (true, _, true, _) => HtTopLeft,
                (_, true, true, _) => HtTopRight,
                (true, _, _, true) => HtBottomLeft,
                (_, true, _, true) => HtBottomRight,
                (true, _, _, _) => HtLeft,
                (_, true, _, _) => HtRight,
                (_, _, true, _) => HtTop,
                (_, _, _, true) => HtBottom,
                _ => 0
            };

            if (hitTest != 0)
            {
                message.Result = new IntPtr(hitTest);
                return;
            }
        }

        if (message.Msg == WmSizing && displaySelector.SelectedItem is DisplayOption option)
        {
            ConstrainSizingRectangle(message, option.Screen);
            return;
        }

        base.WndProc(ref message);
    }

    private void FitWindowToDisplay(Screen screen)
    {
        var frameWidth = Width - ClientSize.Width;
        var frameHeight = Height - ClientSize.Height;
        var clientWidth = Math.Max(ClientSize.Width, MinimumSize.Width - frameWidth);
        var previewHeight = (int)Math.Ceiling(clientWidth * (double)screen.Bounds.Height / screen.Bounds.Width);
        ClientSize = new Size(clientWidth, previewHeight);
    }

    private void ConstrainSizingRectangle(Message message, Screen screen)
    {
        var rectangle = Marshal.PtrToStructure<SizingRectangle>(message.LParam);
        var edge = message.WParam.ToInt32();
        var width = rectangle.Right - rectangle.Left;
        var height = rectangle.Bottom - rectangle.Top;
        var previewAspect = (double)screen.Bounds.Width / screen.Bounds.Height;
        var frameWidth = Width - ClientSize.Width;
        var frameHeight = Height - ClientSize.Height;
        var chromeHeight = frameHeight;
        var minimumWidth = Math.Max(MinimumSize.Width, frameWidth + 1);
        var minimumHeight = Math.Max(MinimumSize.Height, chromeHeight + 1);

        int HeightForWidth(int outerWidth)
        {
            var previewWidth = outerWidth - frameWidth;
            var previewHeight = (int)Math.Ceiling(previewWidth / previewAspect);
            return Math.Max(minimumHeight, previewHeight + chromeHeight);
        }

        int WidthForHeight(int outerHeight)
        {
            var previewHeight = outerHeight - chromeHeight;
            var previewWidth = (int)Math.Ceiling(previewHeight * previewAspect);
            return Math.Max(minimumWidth, previewWidth + frameWidth);
        }

        minimumWidth = WidthForHeight(minimumHeight);
        minimumHeight = HeightForWidth(minimumWidth);

        if (edge is SizingLeft or SizingRight)
        {
            width = Math.Max(width, minimumWidth);
            height = HeightForWidth(width);
            rectangle.Bottom = rectangle.Top + height;
        }
        else if (edge is SizingTop or SizingBottom)
        {
            height = Math.Max(height, minimumHeight);
            width = WidthForHeight(height);
            rectangle.Right = rectangle.Left + width;
        }
        else if (edge is SizingTopLeft or SizingTopRight or SizingBottomLeft or SizingBottomRight)
        {
            var widthLimitedHeight = HeightForWidth(width);
            if (widthLimitedHeight <= height)
            {
                width = Math.Max(width, minimumWidth);
                height = HeightForWidth(width);
            }
            else
            {
                height = Math.Max(height, minimumHeight);
                width = WidthForHeight(height);
            }

            if (edge is SizingTopLeft or SizingBottomLeft)
            {
                rectangle.Left = rectangle.Right - width;
            }
            else
            {
                rectangle.Right = rectangle.Left + width;
            }

            if (edge is SizingTopLeft or SizingTopRight)
            {
                rectangle.Top = rectangle.Bottom - height;
            }
            else
            {
                rectangle.Bottom = rectangle.Top + height;
            }
        }

        Marshal.StructureToPtr(rectangle, message.LParam, false);
        message.Result = new IntPtr(1);
    }

    private void UpdateChromeVisibility()
    {
        if (!Visible || WindowState == FormWindowState.Minimized)
        {
            pointerOutsideSince = null;
            return;
        }

        if (Bounds.Contains(Cursor.Position))
        {
            pointerOutsideSince = null;
            if (chromeHidden)
            {
                SetChromeVisible(true);
            }

            return;
        }

        if (chromeHidden)
        {
            return;
        }

        pointerOutsideSince ??= DateTime.UtcNow;
        if (DateTime.UtcNow - pointerOutsideSince >= TimeSpan.FromMilliseconds(500))
        {
            SetChromeVisible(false);
        }
    }

    private void SetChromeVisible(bool visible)
    {
        if (chromeHidden == !visible)
        {
            return;
        }

        toolbar.Visible = visible;
        chromeHidden = !visible;
    }

    private void ToggleFullscreen()
    {
        if (isFullscreen)
        {
            Bounds = restoreBounds;
            isFullscreen = false;
            return;
        }

        restoreBounds = Bounds;
        Bounds = Screen.FromPoint(Cursor.Position).Bounds;
        isFullscreen = true;
    }

    private void ZoomPreview(int wheelDelta)
    {
        if (isFullscreen || wheelDelta == 0 || displaySelector.SelectedItem is not DisplayOption option)
        {
            return;
        }

        var sourceBounds = option.Screen.Bounds;
        var workArea = Screen.FromRectangle(Bounds).WorkingArea;
        var aspectRatio = (double)sourceBounds.Width / sourceBounds.Height;
        var minimumWidth = Math.Max(
            MinimumSize.Width,
            (int)Math.Ceiling(MinimumSize.Height * aspectRatio));
        var maximumWidth = Math.Max(
            minimumWidth,
            (int)Math.Floor(Math.Min(workArea.Width, workArea.Height * aspectRatio)));
        var scale = Math.Pow(1.1, wheelDelta / 120.0);
        var width = (int)Math.Round(ClientSize.Width * scale);
        width = Math.Clamp(width, minimumWidth, maximumWidth);
        var height = (int)Math.Ceiling(width / aspectRatio);
        var centerX = Left + Width / 2;
        var centerY = Top + Height / 2;

        ClientSize = new Size(width, height);
        Location = new Point(
            Math.Clamp(centerX - Width / 2, workArea.Left, Math.Max(workArea.Left, workArea.Right - Width)),
            Math.Clamp(centerY - Height / 2, workArea.Top, Math.Max(workArea.Top, workArea.Bottom - Height)));
    }

    private sealed class PreviewWheelFilter(MainForm owner) : IMessageFilter
    {
        private const int WmMouseWheel = 0x020A;

        public bool PreFilterMessage(ref Message message)
        {
            if (message.Msg != WmMouseWheel ||
                !owner.Visible ||
                owner.WindowState == FormWindowState.Minimized ||
                owner.isFullscreen)
            {
                return false;
            }

            var cursorPosition = Cursor.Position;
            if (!owner.preview.RectangleToScreen(owner.preview.ClientRectangle).Contains(cursorPosition))
            {
                return false;
            }

            if (owner.toolbar.Visible &&
                owner.toolbar.Bounds.Contains(owner.PointToClient(cursorPosition)))
            {
                return false;
            }

            var wheelDelta = unchecked((short)((message.WParam.ToInt64() >> 16) & 0xFFFF));
            owner.ZoomPreview(wheelDelta);
            return true;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SizingRectangle
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    private void RefreshDisplays()
    {
        var previousDeviceName = (displaySelector.SelectedItem as DisplayOption)?.Screen.DeviceName
            ?? preferredDeviceName;
        displaySelector.Items.Clear();

        foreach (var screen in Screen.AllScreens.OrderBy(screen => screen.DeviceName))
        {
            displaySelector.Items.Add(new DisplayOption(screen));
        }

        var selectedIndex = -1;
        for (var index = 0; index < displaySelector.Items.Count; index++)
        {
            if (displaySelector.Items[index] is DisplayOption option &&
                string.Equals(option.Screen.DeviceName, previousDeviceName, StringComparison.OrdinalIgnoreCase))
            {
                selectedIndex = index;
                break;
            }
        }

        if (selectedIndex < 0 && displaySelector.Items.Count > 0)
        {
            selectedIndex = 0;
        }

        displaySelector.SelectedIndex = selectedIndex;
        startButton.Enabled = selectedIndex >= 0;
        statusLabel.Text = selectedIndex >= 0
            ? $"检测到 {displaySelector.Items.Count} 台显示器"
            : "未检测到可用显示器";
    }

    private void StartCapture()
    {
        if (displaySelector.SelectedItem is not DisplayOption selectedDisplay)
        {
            statusLabel.Text = "请先选择显示器";
            return;
        }

        DxgiDesktopCapture newCapture;
        try
        {
            newCapture = new DxgiDesktopCapture(selectedDisplay.Screen.DeviceName);
        }
        catch (Exception exception) when (
            exception is InvalidOperationException or ExternalException or Win32Exception or SharpGenException or
                ArgumentException or System.Runtime.InteropServices.COMException)
        {
            statusLabel.Text = $"DXGI 初始化失败：{exception.Message}";
            return;
        }

        string? persistenceWarning = null;
        try
        {
            SaveLastDisplayName(selectedDisplay.Screen.DeviceName);
            preferredDeviceName = selectedDisplay.Screen.DeviceName;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            persistenceWarning = $"无法保存上次使用的显示器：{exception.Message}";
        }

        var cancellation = new CancellationTokenSource();
        captureCancellation = cancellation;
        captureFailure = null;
        captureFailureDetails = null;
        var captureBounds = selectedDisplay.Screen.Bounds;
        captureThread = new Thread(() => CaptureLoop(newCapture, captureBounds, cancellation.Token))
        {
            IsBackground = true,
            Name = "DXGI desktop capture"
        };
        captureThread.Start();
        displaySelector.Enabled = false;
        refreshButton.Enabled = false;
        startButton.Enabled = false;
        stopButton.Enabled = true;
        framesSinceUpdate = 0;
        fpsClock.Restart();
        statusLabel.Text = persistenceWarning ?? "正在启动采集...";
        isCapturing = true;
    }

    private static string? ReadLastDisplayName()
    {
        var settingsPath = GetLastDisplaySettingsPath();
        try
        {
            return File.ReadAllText(settingsPath).Trim();
        }
        catch (FileNotFoundException)
        {
            return null;
        }
        catch (DirectoryNotFoundException)
        {
            return null;
        }
    }

    private static void SaveLastDisplayName(string deviceName)
    {
        var settingsPath = GetLastDisplaySettingsPath();
        Directory.CreateDirectory(Path.GetDirectoryName(settingsPath)!);
        File.WriteAllText(settingsPath, deviceName);
    }

    private static string GetLastDisplaySettingsPath()
    {
        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "DisplayCapture",
            "last-display.txt");
    }

    private static bool ReadSkipCloseConfirmation()
    {
        var settingsPath = GetCloseConfirmationSettingsPath();
        try
        {
            return File.ReadAllText(settingsPath).Trim() == "true";
        }
        catch (FileNotFoundException)
        {
            return false;
        }
        catch (DirectoryNotFoundException)
        {
            return false;
        }
    }

    private static void SaveSkipCloseConfirmation(bool skip)
    {
        var settingsPath = GetCloseConfirmationSettingsPath();
        Directory.CreateDirectory(Path.GetDirectoryName(settingsPath)!);
        File.WriteAllText(settingsPath, skip ? "true" : "false");
    }

    private static string GetCloseConfirmationSettingsPath()
    {
        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "DisplayCapture",
            "skip-close-confirmation.txt");
    }

    private void HandleFormClosing(object? sender, FormClosingEventArgs eventArgs)
    {
        if (isCapturing && !skipCloseConfirmation)
        {
            autoHideTimer.Stop();
            using var dialog = new CaptureCloseDialog();
            if (dialog.ShowDialog(this) != DialogResult.Yes)
            {
                eventArgs.Cancel = true;
                autoHideTimer.Start();
                return;
            }

            if (dialog.DoNotRemind)
            {
                try
                {
                    SaveSkipCloseConfirmation(true);
                    skipCloseConfirmation = true;
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    MessageBox.Show(
                        this,
                        $"无法保存“不再提醒”设置：{exception.Message}",
                        "设置保存失败",
                        MessageBoxButtons.OK,
                        MessageBoxIcon.Warning);
                }
            }
        }

        StopCapture();
        autoHideTimer.Stop();
    }

    private void StopCapture()
    {
        isCapturing = false;
        captureCancellation?.Cancel();
        captureThread?.Join();
        captureThread = null;
        captureCancellation?.Dispose();
        captureCancellation = null;
        lock (pendingFrameLock)
        {
            if (pendingFrame is not null)
            {
                RecycleFrame(pendingFrame);
                pendingFrame = null;
            }
        }
        fpsClock.Stop();
        displaySelector.Enabled = true;
        refreshButton.Enabled = true;
        startButton.Enabled = displaySelector.SelectedItem is DisplayOption;
        stopButton.Enabled = false;
        statusLabel.Text = "采集已停止";
        ReleasePreview();
        isCapturing = false;
    }

    private void CaptureLoop(
        DxgiDesktopCapture capture,
        Rectangle captureBounds,
        CancellationToken cancellationToken)
    {
        var stage = "等待 DXGI 帧";
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                reusableFrames.TryDequeue(out var reusableFrame);
                var frame = capture.TryCaptureFrame(100, reusableFrame);
                if (frame is null)
                {
                    if (reusableFrame is not null)
                    {
                        reusableFrames.Enqueue(reusableFrame);
                    }
                    continue;
                }

                try
                {
                    stage = "绘制鼠标指针";
                    using (var graphics = Graphics.FromImage(frame))
                    {
                        DrawMouseCursor(graphics, captureBounds);
                    }

                    stage = "发布预览帧";
                    lock (pendingFrameLock)
                    {
                        if (pendingFrame is not null)
                        {
                            RecycleFrame(pendingFrame);
                        }
                        pendingFrame = frame;
                        frame = null;
                    }

                    RequestFrameDisplay();
                    stage = "等待 DXGI 帧";
                }
                finally
                {
                    frame?.Dispose();
                }
            }
        }
        catch (Exception exception)
        {
            Interlocked.Exchange(
                ref captureFailureDetails,
                $"阶段：{stage}{Environment.NewLine}{exception}");
            Interlocked.Exchange(
                ref captureFailure,
                $"DXGI 采集失败（{stage}）：{exception.GetType().Name}: {exception.Message}");
            RequestFrameDisplay();
        }
        finally
        {
            capture.Dispose();
        }
    }

    private void RequestFrameDisplay()
    {
        if (Interlocked.CompareExchange(ref frameDispatchPending, 1, 0) != 0)
        {
            return;
        }

        if (IsHandleCreated && !IsDisposed)
        {
            BeginInvoke(() =>
            {
                Interlocked.Exchange(ref frameDispatchPending, 0);
                DisplayPendingFrame();
            });
        }
    }

    private void DisplayPendingFrame()
    {
        var failure = Interlocked.Exchange(ref captureFailure, null);
        if (failure is not null)
        {
            StopCapture();
            var details = Interlocked.Exchange(ref captureFailureDetails, null);
            if (details is not null)
            {
                MessageBox.Show(
                    this,
                    details,
                    "DXGI 采集诊断",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Error);
            }

            statusLabel.Text = failure;
            return;
        }

        Bitmap? frame;
        lock (pendingFrameLock)
        {
            frame = pendingFrame;
            pendingFrame = null;
        }

        if (frame is null)
        {
            return;
        }

        var previousFrame = preview.Image;
        preview.Image = frame;
        if (previousFrame is Bitmap bitmap)
        {
            RecycleFrame(bitmap);
        }

        framesSinceUpdate++;
        if (fpsClock.ElapsedMilliseconds >= 1000)
        {
            var resolution = displaySelector.SelectedItem is DisplayOption option
                ? $"{option.Screen.Bounds.Width} × {option.Screen.Bounds.Height}"
                : string.Empty;
            statusLabel.Text = $"正在采集 · {framesSinceUpdate} FPS · {resolution}";
            framesSinceUpdate = 0;
            fpsClock.Restart();
        }
    }

    private static void DrawMouseCursor(Graphics graphics, Rectangle displayBounds)
    {
        var cursorInfo = new CursorInfo
        {
            Size = Marshal.SizeOf<CursorInfo>()
        };

        if (!GetCursorInfo(ref cursorInfo))
        {
            throw new Win32Exception(Marshal.GetLastWin32Error());
        }

        if ((cursorInfo.Flags & CursorShowing) == 0 || cursorInfo.Cursor == IntPtr.Zero)
        {
            return;
        }

        var cursorCopy = CopyIcon(cursorInfo.Cursor);
        if (cursorCopy == IntPtr.Zero)
        {
            var error = Marshal.GetLastWin32Error();
            if (IsStaleCursorHandle(error))
            {
                return;
            }

            throw new Win32Exception(error);
        }

        try
        {
            if (!GetIconInfo(cursorCopy, out var iconInfo))
            {
                var error = Marshal.GetLastWin32Error();
                if (IsStaleCursorHandle(error))
                {
                    return;
                }

                throw new Win32Exception(error);
            }

            try
            {
                var x = cursorInfo.Position.X - displayBounds.X - (int)iconInfo.HotspotX;
                var y = cursorInfo.Position.Y - displayBounds.Y - (int)iconInfo.HotspotY;
                var hdc = graphics.GetHdc();
                try
                {
                    if (!DrawIconEx(hdc, x, y, cursorCopy, 0, 0, 0, IntPtr.Zero, DrawIconNormal))
                    {
                        var error = Marshal.GetLastWin32Error();
                        if (!IsStaleCursorHandle(error))
                        {
                            throw new Win32Exception(error);
                        }
                    }
                }
                finally
                {
                    graphics.ReleaseHdc(hdc);
                }
            }
            finally
            {
                if (iconInfo.Mask != IntPtr.Zero)
                {
                    DeleteObject(iconInfo.Mask);
                }

                if (iconInfo.Color != IntPtr.Zero)
                {
                    DeleteObject(iconInfo.Color);
                }
            }
        }
        finally
        {
            DestroyIcon(cursorCopy);
        }
    }

    private const uint CursorShowing = 0x00000001;
    private const uint DrawIconNormal = 0x00000003;
    private const int ErrorInvalidCursorHandle = 1402;

    private static bool IsStaleCursorHandle(int error)
    {
        return error == ErrorInvalidCursorHandle;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CursorInfo
    {
        public int Size;
        public uint Flags;
        public IntPtr Cursor;
        public Point Position;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IconInfo
    {
        [MarshalAs(UnmanagedType.Bool)]
        public bool IsIcon;

        public uint HotspotX;
        public uint HotspotY;
        public IntPtr Mask;
        public IntPtr Color;
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorInfo(ref CursorInfo cursorInfo);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetIconInfo(IntPtr icon, out IconInfo iconInfo);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr CopyIcon(IntPtr icon);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr icon);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DrawIconEx(
        IntPtr hdc,
        int xLeft,
        int yTop,
        IntPtr icon,
        int width,
        int height,
        uint stepIfAniCur,
        IntPtr flickerFreeDraw,
        uint flags);

    [DllImport("gdi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(IntPtr handle);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ReleaseCapture();

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    private static extern IntPtr SendMessage(IntPtr handle, int message, IntPtr wParam, IntPtr lParam);

    private void ReleasePreview()
    {
        var previousFrame = preview.Image;
        preview.Image = null;
        if (previousFrame is Bitmap bitmap)
        {
            RecycleFrame(bitmap);
        }
    }

    private void RecycleFrame(Bitmap frame)
    {
        reusableFrames.Enqueue(frame);
    }

    private sealed record DisplayOption(Screen Screen)
    {
        public override string ToString()
        {
            var bounds = Screen.Bounds;
            return $"{Screen.DeviceName} ({bounds.Width} × {bounds.Height})";
        }
    }

    private sealed class CaptureCloseDialog : Form
    {
        private readonly CheckBox doNotRemind = new();

        public bool DoNotRemind => doNotRemind.Checked;

        public CaptureCloseDialog()
        {
            Text = "确认关闭";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            StartPosition = FormStartPosition.CenterParent;
            MinimizeBox = false;
            MaximizeBox = false;
            ShowInTaskbar = false;
            ClientSize = new Size(360, 140);

            var message = new Label
            {
                AutoSize = true,
                Location = new Point(16, 16),
                Text = "当前正在采集，确定要直接关闭窗口吗？"
            };

            doNotRemind.AutoSize = true;
            doNotRemind.Location = new Point(16, 52);
            doNotRemind.Text = "不再提醒";

            var confirmButton = new Button
            {
                DialogResult = DialogResult.Yes,
                Location = new Point(168, 96),
                Size = new Size(80, 28),
                Text = "关闭"
            };

            var cancelButton = new Button
            {
                DialogResult = DialogResult.No,
                Location = new Point(256, 96),
                Size = new Size(88, 28),
                Text = "继续采集"
            };

            Controls.AddRange([message, doNotRemind, confirmButton, cancelButton]);
            AcceptButton = confirmButton;
            CancelButton = cancelButton;
        }
    }
}
