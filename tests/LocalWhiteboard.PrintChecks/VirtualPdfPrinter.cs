using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

internal static class VirtualPdfPrinter
{
    internal static void Print(string xpsPath, string destination, string jobName)
    {
        if (File.Exists(destination))
            throw new IOException("Choose an output directory without existing print test files.");
        using var completion = new EventWaitHandle(false, EventResetMode.ManualReset);
        // The virtual printer's output path is supplied for this test job only.
        Marshal.ThrowExceptionForHR(StartXpsPrintJob("Microsoft Print to PDF", "Local Whiteboard test " + jobName,
            destination, IntPtr.Zero, completion.SafeWaitHandle, IntPtr.Zero, 0, out var job, out var stream, IntPtr.Zero));
        try
        {
            var xps = File.ReadAllBytes(xpsPath);
            Marshal.ThrowExceptionForHR(stream.Write(xps, (uint)xps.Length, out var written));
            if (written != xps.Length)
                throw new IOException("The print job did not receive the entire XPS page.");
            Marshal.ThrowExceptionForHR(stream.Close());
            if (!completion.WaitOne(TimeSpan.FromSeconds(30)))
                throw new TimeoutException("Microsoft Print to PDF did not complete the test job.");
            Marshal.ThrowExceptionForHR(job.GetJobStatus(out var status));
            Marshal.ThrowExceptionForHR(status.Result);
            if (status.Completion != JobCompletion.Completed)
                throw new IOException($"Windows print job {status.Id} ended with status {status.Completion}.");
            using var result = File.OpenRead(destination);
            Span<byte> signature = stackalloc byte[5];
            result.ReadExactly(signature);
            if (!signature.SequenceEqual("%PDF-"u8) || result.Length < 512)
                throw new InvalidDataException("The Windows print driver produced an invalid or empty PDF.");
        }
        catch
        {
            _ = job.Cancel();
            throw;
        }
        finally
        {
            _ = Marshal.ReleaseComObject(stream);
            _ = Marshal.ReleaseComObject(job);
        }
    }

    [DllImport("XpsPrint.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int StartXpsPrintJob(string printerName, string jobName, string outputFileName,
        IntPtr progressEvent, SafeWaitHandle completionEvent, IntPtr printablePages, uint printablePageCount,
        [MarshalAs(UnmanagedType.Interface)] out IXpsPrintJob job,
        [MarshalAs(UnmanagedType.Interface)] out IXpsPrintJobStream documentStream, IntPtr printTicketStream);

    [ComImport, Guid("5ab89b06-8194-425f-ab3b-d7a96e350161"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IXpsPrintJob
    {
        [PreserveSig] int Cancel();
        [PreserveSig] int GetJobStatus(out JobStatus status);
    }

    [ComImport, Guid("7a77dc5f-45d6-4dff-9307-d8cb846347ca"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IXpsPrintJobStream
    {
        [PreserveSig] int Read(IntPtr buffer, uint count, out uint read);
        [PreserveSig] int Write([MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 1)] byte[] buffer, uint count, out uint written);
        [PreserveSig] int Close();
    }

    private enum JobCompletion { InProgress, Completed, Cancelled, Failed }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobStatus
    {
        public uint Id;
        public int CurrentDocument, CurrentPage, CurrentPageTotal;
        public JobCompletion Completion;
        public int Result;
    }
}
