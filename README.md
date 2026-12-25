# 显示器采集

一个独立的 Windows 桌面采集预览项目，可选择已连接的显示器并查看实时画面。

程序图标源文件为项目根目录的 `DisplayCapture.ico`，包含多个 Windows 常用分辨率。

## 运行

- Windows 10/11
- .NET 8 SDK

在此目录执行：

```powershell
dotnet run
```

## 发布可执行文件

在此目录执行：

```powershell
dotnet publish --configuration Release --runtime win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true --output publish\win-x64
```

发布后的独立程序位于 `publish\win-x64\DisplayCapture.exe`，面向 Windows x64，不需要另外安装 .NET 运行时。

选择显示器后点击“开始采集”。程序会记住上次启动采集时选择的显示器，并在下次启动时优先选中它；若该显示器未连接，则回退到可用显示器。采集中关闭窗口会先询问是否直接关闭，可选择“不再提醒”保存偏好。点击“窗口置顶”可切换窗口是否保持在其他窗口上方。预览区域和窗口缩放会保持所选显示器的宽高比例；切换显示器后窗口会自动适配。在预览画面内滚动鼠标滚轮可按比例缩放窗口，工具栏上的滚轮操作不受影响。双击预览画面可全屏显示到鼠标所在的显示器，再次双击或按 Esc 还原窗口。鼠标离开窗口约半秒后，工具栏会自动隐藏，鼠标移回窗口时恢复。工具栏浮在预览画面上，显隐时不会移动或缩放预览区域。按住鼠标左键拖动预览画面可移动窗口，也可拖动窗口边缘调整大小。点击“关闭”退出程序；“刷新显示器”可重新枚举当前连接的显示器。

## 当前实现

当前版本在后台线程使用 Windows DXGI Desktop Duplication 和 D3D11 获取所选显示器的新帧，再将最新画面更新到预览，并合成系统鼠标指针。预览每约 16 毫秒检查一次新画面；实际帧率取决于显示器刷新率、GPU 和纹理读回性能，不保证达到 60 FPS。DXGI 采集失败时会显示失败阶段及异常堆栈，方便定位驱动或运行时问题。尚未实现 GPU 直接预览、截图或录制功能。
