using ADMG101.ModApi.Rendering;

namespace EmeraldExpansion.Mods.RemoteScreen.Tests;

/// <summary>
/// The canvas works out what each 8x8 piece looks like after one of the game's drawing calls. The book here keeps the pixels
/// themselves, so each result can be compared with drawing pixel by pixel.
/// </summary>
public class CanvasTests
{
    private const uint Screen = 0x06000000, Picture = 0x02000000;

    [Fact]
    public void FillingPartOfARowOfPiecesLeavesTheRest()
    {
        var book = new Book();
        book.Put(Screen, columns: 3, rows: 2, (_, _) => 1);
        var canvas = new Canvas(book);
        canvas.Fill(new TileGrid(Screen, 3), 5, 3, 12, 9, 7);
        canvas.Finish();
        book.Check(Screen, 3, 2, (x, y) => x is >= 5 and < 17 && y is >= 3 and < 12 ? 7 : 1);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    public void CopyingBetweenUnevenPlacesDrawsEveryPixelWhereTheGameDoes(int transparent)
    {
        var book = new Book();
        book.Put(Picture, columns: 4, rows: 4, (x, y) => (x + (3 * y)) % 5);
        book.Put(Screen, columns: 4, rows: 4, (_, _) => 9);
        var canvas = new Canvas(book);
        canvas.Copy(new TileGrid(Picture, 4), new TileGrid(Screen, 4), new PixelCopy(3, 6, 10, 1, 17, 21), transparent);
        canvas.Finish();
        book.Check(Screen, 4, 4, (x, y) =>
        {
            if (x is < 10 or >= 27 || y is < 1 or >= 22)
            {
                return 9;
            }

            int drawn = (x - 7 + (3 * (y + 5))) % 5;
            return drawn == transparent ? 9 : drawn;
        });
    }

    [Fact]
    public void APieceNothingExplainsIsLeftOutUntilItIsCoveredWhole()
    {
        var book = new Book();
        var canvas = new Canvas(book);
        canvas.Fill(new TileGrid(Screen, 1), 0, 0, 8, 4, 2);
        canvas.Finish();
        Assert.Empty(book.Added);
        canvas.Fill(new TileGrid(Screen, 1), 0, 0, 8, 8, 2);
        canvas.Finish();
        Assert.Equal(Enumerable.Repeat(2, 64), Assert.Single(book.Added).Pixels);
    }

    private sealed class Pixels(int[] pixels, uint address) : Tile
    {
        public int[] Values => pixels;

        public uint Address => address;

        public override Tile Draw(Tile source, in PixelCopy part, int transparent = -1)
        {
            int[] drawn = [.. pixels];
            for (int y = 0; y < part.Height; y++)
            {
                for (int x = 0; x < part.Width; x++)
                {
                    int color = ((Pixels)source).Values[((part.SourceY + y) * 8) + part.SourceX + x];
                    if (color != transparent)
                    {
                        drawn[((part.Y + y) * 8) + part.X + x] = color;
                    }
                }
            }

            return new Pixels(drawn, address);
        }
    }

    private sealed class Book : ITileBook
    {
        private readonly Dictionary<uint, Pixels> _tiles = [];

        public List<(uint Address, int[] Pixels)> Added { get; } = [];

        public void Put(uint address, int columns, int rows, Func<int, int, int> color)
        {
            for (int tile = 0; tile < columns * rows; tile++)
            {
                uint at = address + (uint)(tile * 32);
                _tiles[at] = new Pixels(Piece(tile, columns, color), at);
            }
        }

        public void Check(uint address, int columns, int rows, Func<int, int, int> color)
        {
            foreach (var (at, pixels) in Added)
            {
                _tiles[at] = new Pixels(pixels, at);
            }

            for (int tile = 0; tile < columns * rows; tile++)
            {
                Assert.Equal(Piece(tile, columns, color), _tiles[address + (uint)(tile * 32)].Values);
            }
        }

        private static int[] Piece(int tile, int columns, Func<int, int, int> color) =>
            [.. Enumerable.Range(0, 64).Select(i => color((tile % columns * 8) + (i % 8), (tile / columns * 8) + (i / 8)))];

        public Tile? At(uint address) => _tiles.GetValueOrDefault(address);

        public Tile Flat(int color) => new Pixels([.. Enumerable.Repeat(color, 64)], 0);

        public Tile Letter(uint source, uint colors) => throw new NotSupportedException();

        public Tile Bits(uint source, int color) => throw new NotSupportedException();

        public void Add(Tile tile) => Added.Add((((Pixels)tile).Address, ((Pixels)tile).Values));

        public void AddUnpacked(uint source, int frame, uint address, int size) => throw new NotSupportedException();
    }
}
