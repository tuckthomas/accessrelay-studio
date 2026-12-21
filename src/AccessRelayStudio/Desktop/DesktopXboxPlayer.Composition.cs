using System.Runtime.InteropServices;
using AccessRelayStudio.RemotePlay;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace AccessRelayStudio.Desktop;

public sealed partial class DesktopXboxPlayer
{
    private SwapChainPanel? _videoPanel;
    private nint _nativePanel;

    // The connection owns the GStreamer sink. The dispatcher owns the panel.
    // Only initial attachment and a change of source dimensions require UI work.
    internal XboxVideoTarget CreateVideoTarget()
    {
        var dispatcher = DispatcherQueue;
        return new XboxVideoTarget(
            (chain, width, height, ct) => OnDispatcher(() => { AttachVideo(chain, width, height); return true; }, ct),
            ct => OnDispatcher(CreateVideoWindow, ct),
            (width, height) => dispatcher.TryEnqueue(() =>
            {
                if (_closing || _videoPanel is not { } panel) return;
                panel.Width = width;
                panel.Height = height;
            }));

        async Task<T> OnDispatcher<T>(Func<T> action, CancellationToken ct)
        {
            var result = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            // A cancelled, queued callback must never touch a borrowed swap chain.
            // Once the UI claims it, keep the sink alive until SetSwapChain returns.
            int pending = 1;
            using var stop = ct.Register(() =>
            {
                if (Interlocked.Exchange(ref pending, 0) == 1) result.TrySetCanceled(ct);
            });
            if (!dispatcher.TryEnqueue(() =>
            {
                if (Interlocked.Exchange(ref pending, 0) == 0) return;
                if (_closing) { result.TrySetCanceled(); return; }
                try { result.TrySetResult(action()); }
                catch (Exception e) { result.TrySetException(e); }
            })) throw new OperationCanceledException("The Xbox player dispatcher has closed.", ct);
            return await result.Task.ConfigureAwait(false);
        }
    }

    // Microsoft.UI.Xaml.Media.DXInterop.idl, ISwapChainPanelNative after IUnknown.
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int SetSwapChain(nint panel, nint swapChain);

    private static int ConnectPanel(nint panel, nint swapChain) =>
        Marshal.GetDelegateForFunctionPointer<SetSwapChain>(
            Marshal.ReadIntPtr(Marshal.ReadIntPtr(panel), 3 * nint.Size))(panel, swapChain);

    private void AttachVideo(nint chain, int width, int height)
    {
        // One panel unit per source pixel. The Viewbox scales the whole surface
        // uniformly, including across DPI changes, without resizing decoder buffers.
        var panel = new SwapChainPanel { Width = width, Height = height };
        var view = new Viewbox { Child = panel, Stretch = Stretch.Uniform, IsHitTestVisible = false };
        Guid iid = new("63aad0b8-7c24-40ff-85a8-640d944cc325");
        var obj = ((WinRT.IWinRTObject)panel).NativeObject;
        Marshal.ThrowExceptionForHR(Marshal.QueryInterface(obj.ThisPtr, in iid, out var native));
        try
        {
            VideoArea.Children.Add(view);
            Marshal.ThrowExceptionForHR(ConnectPanel(native, chain));
            _nativePanel = native;
            _videoPanel = panel;
        }
        catch
        {
            Marshal.Release(native);
            VideoArea.Children.Remove(view);
            throw;
        }
    }

    private void DetachVideo()
    {
        if (_nativePanel != 0)
        {
            try { ConnectPanel(_nativePanel, 0); }
            finally
            {
                Marshal.Release(_nativePanel);
                _nativePanel = 0;
                _videoPanel = null;
            }
        }
        VideoArea.Children.Clear();
        if (_videoWindow != 0)
        {
            DestroyWindow(_videoWindow);
            _videoWindow = 0;
        }
    }

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern bool DestroyWindow(nint hwnd);

    private nint CreateVideoWindow()
    {
        var client = AppWindow.ClientSize;
        const uint child = 0x40000000, visible = 0x10000000, disabled = 0x08000000,
            clipSiblings = 0x04000000, clipChildren = 0x02000000, blackRect = 4;
        _videoWindow = CreateWindowExW(0, "STATIC", "", child | visible | disabled | clipSiblings | clipChildren | blackRect,
            0, 0, client.Width, client.Height, _frame, 0, 0, 0);
        if (_videoWindow == 0) throw new InvalidOperationException("Studio could not create the playback surface.");
        LayoutPlayer();
        return _videoWindow;
    }
}
