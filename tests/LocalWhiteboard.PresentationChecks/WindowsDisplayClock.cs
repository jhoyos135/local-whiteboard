using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using Vortice.DXGI;

// These samples calibrate the compositor measurements. Neither API measures panel response.
internal static class WindowsDisplayClock
{
    internal static List<DisplayClockSample> Read(string displayName, CancellationToken cancellation)
    {
        using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
        for (uint index = 0; factory.EnumAdapters1(index, out var adapter).Success; index++)
        {
            using (adapter)
            {
                for (uint ordinal = 0; adapter.EnumOutputs(ordinal, out var output).Success; ordinal++)
                {
                    using (output)
                    {
                        if (string.Equals(output.Description.DeviceName, displayName, StringComparison.OrdinalIgnoreCase))
                            return ReadOutput(output, cancellation);
                    }
                }
            }
        }
        throw new IOException("The display clock could not identify the capture output.");
    }

    private static List<DisplayClockSample> ReadOutput(IDXGIOutput output, CancellationToken cancellation)
    {
        var result = new List<DisplayClockSample>();
        var nativeSize = (uint)Marshal.SizeOf<DwmTimingInfo>();
        while (!cancellation.IsCancellationRequested)
        {
            if (result.Count == 16_000)
                throw new IOException("The display clock did not stay within the expected sampling rate.");
            var waitStarted = Stopwatch.GetTimestamp();
            output.WaitForVBlank();
            var waitReturned = Stopwatch.GetTimestamp();
            var timing = new DwmTimingInfo { Size = nativeSize };
            var status = DwmGetCompositionTimingInfo(IntPtr.Zero, ref timing);
            result.Add(new DisplayClockSample(waitStarted, waitReturned, status, timing.RefreshNumerator,
                timing.RefreshDenominator, timing.RefreshPeriod, timing.VBlank, timing.Refresh,
                timing.LastDisplayedQpc, timing.LastDisplayedRefresh, timing.FramesDropped, timing.FramesMissed));
        }
        return result;
    }

    internal sealed record DisplayClockSample(long WaitStartedQpc, long WaitReturnedQpc, int DwmStatus,
        uint RefreshNumerator, uint RefreshDenominator, ulong RefreshPeriodQpc, ulong VBlankQpc, ulong Refresh,
        ulong LastDisplayedQpc, ulong LastDisplayedRefresh, ulong FramesDropped, ulong FramesMissed);

    // The Windows SDK defines DWM_TIMING_INFO under pshpack1.h, including on x64.
    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct DwmTimingInfo
    {
        public uint Size;
        public uint RefreshNumerator;
        public uint RefreshDenominator;
        public ulong RefreshPeriod;
        public uint ComposeNumerator;
        public uint ComposeDenominator;
        public ulong VBlank;
        public ulong Refresh;
        public uint DirectXRefresh;
        public ulong ComposeQpc;
        public ulong Frame;
        public uint DirectXPresent;
        public ulong RefreshFrame;
        public ulong FrameSubmitted;
        public uint DirectXPresentSubmitted;
        public ulong FrameConfirmed;
        public uint DirectXPresentConfirmed;
        public ulong RefreshConfirmed;
        public uint DirectXRefreshConfirmed;
        public ulong FramesLate;
        public uint FramesOutstanding;
        public ulong FrameDisplayed;
        public ulong LastDisplayedQpc;
        public ulong LastDisplayedRefresh;
        public ulong FrameComplete;
        public ulong FrameCompleteQpc;
        public ulong FramePending;
        public ulong FramePendingQpc;
        public ulong FramesDisplayed;
        public ulong FramesComplete;
        public ulong FramesPending;
        public ulong FramesAvailable;
        public ulong FramesDropped;
        public ulong FramesMissed;
        public ulong RefreshNextDisplayed;
        public ulong RefreshNextPresented;
        public ulong RefreshesDisplayed;
        public ulong RefreshesPresented;
        public ulong RefreshStarted;
        public ulong PixelsReceived;
        public ulong PixelsDrawn;
        public ulong BuffersEmpty;
    }

    [DllImport("dwmapi.dll", ExactSpelling = true)]
    private static extern int DwmGetCompositionTimingInfo(IntPtr window, ref DwmTimingInfo timing);
}
