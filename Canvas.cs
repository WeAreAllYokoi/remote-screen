using ADMG101.ModApi.Rendering;

namespace EmeraldExpansion.Mods.RemoteScreen;

/// <summary>A picture made of 8x8 pieces, row by row, in the game's memory.</summary>
/// <param name="Address">Its first piece.</param>
/// <param name="Columns">How many pieces a row has.</param>
internal readonly record struct TileGrid(uint Address, uint Columns)
{
    public uint At(int column, int row) => Address + (uint)(((row * (int)Columns) + column) * 32);
}

/// <summary>
/// One of the game's drawing calls, worked out on the pieces it draws on before the game does it: each starts as what is in memory and
/// goes into the book once the call's every part is on it (<see cref="Finish"/>).
/// </summary>
internal sealed class Canvas(ITileBook book)
{
    private readonly Dictionary<uint, Tile?> _tiles = [];

    public void Finish()
    {
        foreach (var tile in _tiles.Values)
        {
            if (tile is not null)
            {
                book.Add(tile);
            }
        }

        _tiles.Clear();
    }

    /// <summary>Fills a rectangle of pixels with one color.</summary>
    public void Fill(TileGrid grid, int x, int y, int width, int height, int color)
    {
        var flat = book.Flat(color);
        Copy((_, _) => flat, grid, new PixelCopy(0, 0, x, y, width, height), -1, isFlat: true);
    }

    /// <summary>Draws a rectangle of pixels of another picture, leaving out color <paramref name="transparent"/> (-1 for none).</summary>
    public void Copy(TileGrid from, TileGrid grid, in PixelCopy copy, int transparent) =>
        Copy((column, row) => book.At(from.At(column, row)), grid, copy, transparent);

    /// <inheritdoc cref="Copy(TileGrid, TileGrid, in PixelCopy, int)"/>
    public void Copy(Func<int, int, Tile?> from, TileGrid grid, in PixelCopy copy, int transparent, bool isFlat = false)
    {
        var (fromX, fromY, x, y, width, height) = copy;
        for (int row = y; row < y + height;)
        {
            int sourceY = isFlat ? 0 : fromY + row - y, rows = Math.Min(y + height - row, 8 - Math.Max(row & 7, sourceY & 7));
            for (int column = x; column < x + width;)
            {
                int sourceX = isFlat ? 0 : fromX + column - x, columns = Math.Min(x + width - column, 8 - Math.Max(column & 7, sourceX & 7));
                Draw(grid.At(column >> 3, row >> 3), from(sourceX >> 3, sourceY >> 3), new PixelCopy(sourceX & 7, sourceY & 7, column & 7, row & 7, columns, rows), transparent);
                column += columns;
            }

            row += rows;
        }
    }

    // A piece nothing explains stays unknown until something covers it whole
    private void Draw(uint address, Tile? source, in PixelCopy part, int transparent)
    {
        if (!_tiles.TryGetValue(address, out var tile))
        {
            tile = book.At(address);
        }

        if (part is { Width: 8, Height: 8 } && transparent < 0)
        {
            tile ??= book.Flat(0);
        }

        _tiles[address] = source is null ? null : tile?.Draw(source, part, transparent);
    }
}
