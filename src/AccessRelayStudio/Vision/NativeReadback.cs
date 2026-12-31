using AccessRelayStudio.Core;

namespace AccessRelayStudio.Vision;

internal sealed partial class D3D11ClassifiedSurface : IVisionTileFrame
{
    byte[] IVisionTileFrame.PixelStorage =>
        _pixels ??= GC.AllocateUninitializedArray<byte>(checked(_width * _height * 4));
    byte[] IVisionTileFrame.TileStates => _tiles;

    void IVisionTileFrame.EnsureTile(int tile)
    {
        if (_tiles[tile] == Available) return;
        if (_tiles[tile] == 0 && ++_misses > 12) ReadPixels();
        else { _tiles[tile] = Pending; Flush(); }
    }
}

internal sealed partial class D3D12ClassifiedSurface : IVisionTileFrame
{
    byte[] IVisionTileFrame.PixelStorage =>
        _pixels ??= GC.AllocateUninitializedArray<byte>(checked(_width * _height * 4));
    byte[] IVisionTileFrame.TileStates => _tiles;

    void IVisionTileFrame.EnsureTile(int tile)
    {
        if (_tiles[tile] == Available) return;
        if (_tiles[tile] == 0 && ++_misses > 12) ReadPixels();
        else { _tiles[tile] = Pending; Flush(); }
    }
}
