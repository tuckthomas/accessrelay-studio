namespace AccessRelayStudio.Vision;

internal interface ICapturedFrameSurface
{
    byte[] ReadPixels();
    long CpuReadbackBytes { get; }
    double CpuReadbackMs { get; }
}
