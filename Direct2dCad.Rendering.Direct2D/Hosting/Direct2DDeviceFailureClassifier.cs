using SharpGen.Runtime;

namespace Direct2dCad.Rendering.Direct2D.Hosting;

internal static class Direct2DDeviceFailureClassifier
{
    private const int D3D9DeviceLost = unchecked((int)0x88760868);
    private const int D3D9DeviceNotReset = unchecked((int)0x88760869);
    private const int D3D9DeviceRemoved = unchecked((int)0x88760870);
    private const int D3D9DeviceHung = unchecked((int)0x88760874);

    internal static bool IsRecoverable(Result result)
    {
        return result == Vortice.Direct2D1.ResultCode.RecreateTarget ||
               result == Vortice.DXGI.ResultCode.DeviceRemoved ||
               result == Vortice.DXGI.ResultCode.DeviceReset ||
               result == Vortice.DXGI.ResultCode.DeviceHung ||
               result == Vortice.DXGI.ResultCode.DriverInternalError ||
               result == Vortice.DXGI.ResultCode.AccessLost ||
               result.Code is D3D9DeviceLost or D3D9DeviceNotReset or D3D9DeviceRemoved or D3D9DeviceHung;
    }

    // Interop surfaces the same HRESULTs as COMException as well (Direct2DFailureFilter.IsDeviceLoss).
    internal static bool IsRecoverable(Exception exception) => exception switch
    {
        SharpGenException native => IsRecoverable(native.ResultCode),
        System.Runtime.InteropServices.COMException native => IsRecoverable(new Result(native.HResult)),
        _ => false
    };
}
