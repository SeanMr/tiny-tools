using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace DisplayCapture;

internal sealed class DxgiDesktopCapture : IDisposable
{
    private const int DxgiErrorNotFound = unchecked((int)0x887A0002);
    private const int DxgiErrorWaitTimeout = unchecked((int)0x887A0027);

    private readonly ID3D11Device device;
    private readonly ID3D11DeviceContext context;
    private readonly IDXGIOutputDuplication duplication;
    private ID3D11Texture2D? stagingTexture;
    private bool disposed;

    public DxgiDesktopCapture(string deviceName)
    {
        using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();

        for (uint adapterIndex = 0; ; adapterIndex++)
        {
            IDXGIAdapter1 adapter;
            try
            {
                factory.EnumAdapters1(adapterIndex, out adapter);
            }
            catch (Exception exception) when (exception.HResult == DxgiErrorNotFound)
            {
                throw new InvalidOperationException($"未找到显示器 {deviceName} 对应的 DXGI 输出。");
            }

            using (adapter)
            {
                for (uint outputIndex = 0; ; outputIndex++)
                {
                    IDXGIOutput output;
                    try
                    {
                        adapter.EnumOutputs(outputIndex, out output);
                    }
                    catch (Exception exception) when (exception.HResult == DxgiErrorNotFound)
                    {
                        break;
                    }

                    using (output)
                    {
                        if (!string.Equals(
                            output.Description.DeviceName,
                            deviceName,
                            StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        using var output1 = output.QueryInterface<IDXGIOutput1>();
                        D3D11.D3D11CreateDevice(
                            adapter,
                            DriverType.Unknown,
                            DeviceCreationFlags.BgraSupport,
                            new[] { FeatureLevel.Level_11_0 },
                            out var createdDevice,
                            out _,
                            out var createdContext).CheckError();

                        try
                        {
                            var createdDuplication = output1.DuplicateOutput(createdDevice);
                            device = createdDevice;
                            context = createdContext;
                            duplication = createdDuplication;
                            return;
                        }
                        catch
                        {
                            createdContext.Dispose();
                            createdDevice.Dispose();
                            throw;
                        }
                    }
                }
            }
        }
    }

    public Bitmap? TryCaptureFrame(uint timeoutMilliseconds = 100, Bitmap? reusableBitmap = null)
    {
        ObjectDisposedException.ThrowIf(disposed, this);

        OutduplFrameInfo frameInfo = default;
        IDXGIResource desktopResource;
        try
        {
            duplication.AcquireNextFrame(timeoutMilliseconds, out frameInfo, out desktopResource).CheckError();
        }
        catch (Exception exception) when (exception.HResult == DxgiErrorWaitTimeout)
        {
            return null;
        }

        if (desktopResource is null)
        {
            duplication.ReleaseFrame();
            throw new InvalidOperationException("DXGI 获取帧成功，但返回的桌面资源为空。");
        }

        try
        {
            using (desktopResource)
            using (var desktopTexture = desktopResource.QueryInterface<ID3D11Texture2D>())
            {
                EnsureStagingTexture(desktopTexture.Description);
                context.CopyResource(stagingTexture!, desktopTexture);

                var mapped = context.Map(
                    stagingTexture!,
                    0,
                    MapMode.Read,
                    Vortice.Direct3D11.MapFlags.None);
                try
                {
                    var description = stagingTexture!.Description;
                    return CopyMappedTextureToBitmap(
                        mapped,
                        checked((int)description.Width),
                        checked((int)description.Height),
                        reusableBitmap);
                }
                finally
                {
                    context.Unmap(stagingTexture!, 0);
                }
            }
        }
        finally
        {
            duplication.ReleaseFrame();
        }
    }

    private void EnsureStagingTexture(Texture2DDescription sourceDescription)
    {
        if (stagingTexture is not null &&
            stagingTexture.Description.Width == sourceDescription.Width &&
            stagingTexture.Description.Height == sourceDescription.Height &&
            stagingTexture.Description.Format == sourceDescription.Format)
        {
            return;
        }

        stagingTexture?.Dispose();
        stagingTexture = device.CreateTexture2D(new Texture2DDescription
        {
            Width = sourceDescription.Width,
            Height = sourceDescription.Height,
            MipLevels = 1,
            ArraySize = 1,
            Format = sourceDescription.Format,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Staging,
            BindFlags = BindFlags.None,
            CPUAccessFlags = CpuAccessFlags.Read,
            MiscFlags = ResourceOptionFlags.None
        });
    }

    private static unsafe Bitmap CopyMappedTextureToBitmap(
        MappedSubresource mapped,
        int width,
        int height,
        Bitmap? reusableBitmap)
    {
        var bitmap = reusableBitmap;
        if (bitmap is null ||
            bitmap.Width != width ||
            bitmap.Height != height ||
            bitmap.PixelFormat != PixelFormat.Format32bppArgb)
        {
            reusableBitmap?.Dispose();
            bitmap = new Bitmap(width, height, PixelFormat.Format32bppArgb);
        }

        var bitmapData = bitmap.LockBits(
            new Rectangle(0, 0, width, height),
            ImageLockMode.WriteOnly,
            PixelFormat.Format32bppArgb);

        var copySucceeded = false;
        try
        {
            var rowBytes = checked(width * 4);
            for (var y = 0; y < height; y++)
            {
                var source = (byte*)mapped.DataPointer + y * mapped.RowPitch;
                var destination = (byte*)bitmapData.Scan0 + y * bitmapData.Stride;
                Buffer.MemoryCopy(source, destination, Math.Abs(bitmapData.Stride), rowBytes);
            }

            copySucceeded = true;
            return bitmap;
        }
        finally
        {
            bitmap.UnlockBits(bitmapData);
            if (!copySucceeded)
            {
                bitmap.Dispose();
            }
        }
    }

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }

        disposed = true;
        stagingTexture?.Dispose();
        duplication.Dispose();
        context.Dispose();
        device.Dispose();
    }
}
