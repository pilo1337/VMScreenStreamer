using System.Drawing;
namespace VmScreenStreamer.Capture;
public interface IDesktopCapture : IDisposable
{
    string Name { get; }
    Size GetDesktopSize();
    Bitmap CaptureFrame();
}
