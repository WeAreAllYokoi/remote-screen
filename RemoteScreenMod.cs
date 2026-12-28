using ADMG101.ModApi.Rendering;
using ADMG101.ModApi.Servers;
using ADMG101.ModApi.Symbols;
using EmeraldExpansion.Sdk;
using EmeraldExpansion.Sdk.Data;

namespace EmeraldExpansion.Mods.RemoteScreen;

/// <summary>
/// Says how Emerald Expansion draws what isn't in the ROM as it is: letters, windows, text on sprites, and pictures it unpacks or works
/// out. The game's own calls are read as it makes them, which changes nothing in the game. Asking it how large a packed picture is, and
/// reading the head that maps show and a link battle's opening, take a little of its time. Every game of a process shares the hooks; what one game is in the
/// middle of is kept by thread.
/// </summary>
public sealed partial class RemoteScreenMod : IMod, IGameTiles
{
    private const uint ObjectVram = 0x06010000, BattleBorder = 0x06000240;
    private const int BattleBorderTiles = 9, SpritesMax = 64, WindowsMax = 32;

    // struct Window, window.h, and struct TextPrinterTemplate, text.h: the build pads every struct and union to 4 bytes
    private const uint WindowStride = 12, WindowWidth = 3, WindowHeight = 4, WindowTileData = 8;
    private const uint PrinterType = 4, PrinterWindowId = 8, PrinterCurrentX = 15, PrinterCurrentY = 16;

    // struct TextGlyph, text.h: 4 pieces, then the letter's size
    private const uint GlyphWidth = 128, GlyphHeight = 129;

    // struct Sprite, sprite.h: data[1] to data[4] of sprites that share a text are the next ones and where their picture is.
    // Its size and data's offset come from the build's layout: build 45's Sprite is 4 bytes longer than build 44's.
    private const uint SpriteNextX = 2, SpriteNextY = 4, SpriteSource = 6;

    // struct PokedexCryScreen, pokedex_cry_screen.c: the height of the sound wave's last point
    private const uint CryPreviousY = 18;

    // By shape, then size, in pieces
    private static readonly byte[] SpriteWidths = [1, 2, 4, 8, 2, 4, 4, 8, 1, 1, 2, 4, 1, 1, 1, 1];
    private static readonly byte[] SpriteHeights = [1, 2, 4, 8, 1, 1, 2, 4, 2, 4, 4, 8, 1, 1, 1, 1];

    private static ITileBook? s_book;
    private static Action<IGameUnpacker>? s_takeOver;
    private static ModLog? s_log;
    private static int s_failed;
    private static OtherPlayers? s_others;
    private static uint s_windows, s_sprites, s_spriteSize, s_spriteData, s_glyph, s_textColor;

    [ThreadStatic] private static Canvas? t_canvas;
    [ThreadStatic] private static Tile?[]? t_letter;
    [ThreadStatic] private static int t_letterShift, t_lastWidth;
    [ThreadStatic] private static bool t_isNewLetter;

    private IGameFunctions _functions = null!;

    /// <inheritdoc/>
    public void RecordTo(ITileBook book) => s_book = book;

    /// <inheritdoc/>
    public void TakeOver(Action<IGameUnpacker> run) => s_takeOver = run;

    /// <inheritdoc/>
    public void Load(Mod mod)
    {
        s_log = mod.Log;
        s_providers = mod.Providers;
        var game = ExpansionSdk.Attach(mod);
        _functions = game.Functions;
        s_windows = game.Symbols.Address("gWindows");
        s_sprites = game.Symbols.Address("gSprites");
        s_spriteSize = (uint)game.Layout.Struct("Sprite").Size;
        s_spriteData = (uint)game.Layout.Struct("Sprite")["data"].Offset;
        s_glyph = game.Symbols.Address("gCurGlyph");
        s_textColor = game.Symbols.Address("sLastTextColor");
        HookLetters();
        HookWindows();
        HookSprites();
        HookUnpacking();
        if (game.Layout.Structs.ContainsKey("CharacterLook"))
        {
            HookCharacters(game);
        }

        HookBattles(game);
        HookPokedex(game);
        _ = new StraightIn(game);

        // The start of the main loop's work: the game is whole between two frames
        _functions.Hook("PlayTimeCounter_Update", context =>
        {
            FlushMade();
            StraightIn.EndFrame();
            if (Interlocked.Exchange(ref s_takeOver, null) is { } run)
            {
                var unpacker = new Unpacker(_functions, game, context);
                s_others = new OtherPlayers(game, _functions, context, unpacker);
                run(unpacker);
            }
        });

        // A PC showing a server's game: other players around the player, from what the server sends. Only while this PC's game is
        // taken over, on its thread.
        mod.Provide<IGamePeople>(new People());
        mod.Provide<Action<GuestContext, string, byte[], uint, int>>(ModKey.Of(mod.Manifest.Id, RecordMadeKey), RecordMade);
        mod.Provide<IGameTiles>(this);
        mod.Provide<IGameSound>(new GameSound(game));
        mod.Provide<IGameStart>(new StraightInStart());
    }

    private sealed class StraightInStart : IGameStart
    {
        public void GoStraightIn(Action<bool> show) => StraightIn.Begin(show);
    }

    private sealed class People : IGamePeople
    {
        public void Update(in OtherPlayer player)
        {
            var (map, x, y, elevation, facing, travel, _) = player.Spot;
            s_others?.Update((int)player.Change, player.Number, new OtherPlayers.Spot(map, x, y, elevation, (byte)facing, (byte)travel), player.Appearance);
        }

        public IReadOnlyList<PersonSprite> Draw(in PlayerCamera camera, bool withFollowers) => s_others is not { } others ? []
            : [.. others.Draw(camera.Map, camera.X, camera.Y, new OtherPlayers.TimeTint(camera.Blend0, camera.Blend1, camera.Weight, camera.WeatherColors, camera.Daylight), camera.HasNoShadows, withFollowers)
                .Select(s => new PersonSprite(s.X, s.Y, s.Width, s.Height, s.Priority, s.FlipX, s.Bottom, s.Tiles, s.Palette, s.SemiTransparent))];
    }

    private void On(string function, Action<GuestContext, ITileBook, Canvas> read) => _functions.Hook(function, context =>
    {
        if (s_book is not { } book)
        {
            return;
        }

        var canvas = t_canvas ??= new Canvas(book);
        try
        {
            read(context, book, canvas);
            canvas.Finish();
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or OverflowException or IndexOutOfRangeException)
        {
            // The game goes on as if nothing was read; what it drew stays blank for the viewer
            if (Interlocked.Increment(ref s_failed) <= 5)
            {
                s_log?.Warn($"{function} could not be read: {error.Message}");
            }
        }
    });

    private void HookLetters()
    {
        On("DecompressGlyphTile", (context, book, _) =>
        {
            uint piece = (context.Argument(1) - s_glyph) / 32;
            if (piece < 4)
            {
                (t_letter ??= new Tile?[4])[piece] = book.Letter(context.Argument(0), Peek<uint>(s_textColor));
                t_isNewLetter = true;
            }
        });

        On("CopyGlyphToVRAM", (context, _, canvas) =>
        {
            uint printer = context.Argument(0);
            bool isSprite = Peek<byte>(printer + PrinterType) != 0;
            uint id = Peek<byte>(printer + PrinterWindowId);
            var (grid, height) = isSprite ? SpriteGrid(id) : WindowGrid(id);
            int x = Peek<byte>(printer + PrinterCurrentX), y = Peek<byte>(printer + PrinterCurrentY);
            int width = Peek<byte>(s_glyph + GlyphWidth), letterHeight = Peek<byte>(s_glyph + GlyphHeight);

            // A letter cut off at a sprite's edge goes on in the next sprite, where the game has shifted it left (OffsetCurrGlyph)
            t_letterShift = isSprite && !t_isNewLetter && width < t_lastWidth ? t_letterShift + t_lastWidth - width : 0;
            (t_lastWidth, t_isNewLetter) = (width, false);
            if (t_letter is { } letter)
            {
                canvas.Copy((column, row) => column < 2 && row < 2 ? letter[(row * 2) + column] : null, grid,
                    new PixelCopy(t_letterShift, 0, x, y, Math.Min(width, ((int)grid.Columns * 8) - x), Math.Min(letterHeight, height - y)), transparent: 0);
            }
        });
    }

    private void HookWindows()
    {
        // struct Bitmap, blit.h: pixels, then width and height
        On("FillBitmapRect4Bit", (context, _, canvas) =>
        {
            var (grid, width, height) = Bitmap(context.Argument(0));
            int x = (ushort)context.Argument(1), y = (ushort)context.Argument(2);
            canvas.Fill(grid, x, y, Math.Min((ushort)context.Argument(3), width - x), Math.Min((ushort)context.Argument(4), height - y), (int)context.Argument(5) & 0xF);
        });

        On("BlitBitmapRect4Bit", (context, _, canvas) =>
        {
            var (from, _, fromHeight) = Bitmap(context.Argument(0));
            TellMade(from.Address, from.Columns * ((uint)(fromHeight + 7) / 8) * 32);
            var (grid, width, height) = Bitmap(context.Argument(1));
            int x = (ushort)context.Argument(4), y = (ushort)context.Argument(5), transparent = (byte)context.Argument(8);
            var copy = new PixelCopy((ushort)context.Argument(2), (ushort)context.Argument(3), x, y,
                Math.Min((ushort)context.Argument(6), width - x), Math.Min((ushort)context.Argument(7), height - y));
            canvas.Copy(from, grid, copy, transparent == 0xFF ? -1 : transparent);
        });

        On("ScrollWindow", (context, _, canvas) =>
        {
            var (grid, height) = WindowGrid(context.Argument(0));
            int down = (int)context.Argument(1) & 0xFF, distance = Math.Min((int)context.Argument(2) & 0xFF, height), width = (int)grid.Columns * 8;
            if (down > 1)
            {
                return;
            }

            canvas.Copy(grid, grid, new PixelCopy(0, down == 0 ? distance : 0, 0, down == 0 ? 0 : distance, width, height - distance), -1);
            canvas.Fill(grid, 0, down == 0 ? height - distance : 0, width, distance, (int)context.Argument(3) & 0xF);
        });

        // The battle menus' border: its see-through pixels get the last color
        On("FillAroundBattleWindows", (_, book, canvas) =>
        {
            for (uint i = 0; i < BattleBorderTiles; i++)
            {
                if (book.At(BattleBorder + (i * 32)) is { } piece)
                {
                    book.Add(book.Flat(0xF).Draw(piece, new PixelCopy(0, 0, 0, 0, 8, 8), transparent: 0));
                }
            }
        });
    }

    private void HookSprites()
    {
        On("FillSpriteRectColor", (context, _, canvas) => FillSprites(context, canvas, (int)context.Argument(5) & 0xF, 0));
        On("FillSpriteRectSprite", (context, _, canvas) => FillSprites(context, canvas, -1, 0));
        On("FillSpriteRectSpriteWithSprite", (context, _, canvas) => FillSprites(context, canvas, -1, context.Argument(5)));
    }

    // FillSpriteRect, sprite.c: fills part of one sprite, or of several that sit side by side, with a color or their own picture
    private static void FillSprites(GuestContext context, Canvas canvas, int color, uint source)
    {
        int left = (int)context.Argument(1), top = (int)context.Argument(2), right = left + (int)context.Argument(3), bottom = top + (int)context.Argument(4);
        uint rowStart = context.Argument(0);
        var (first, height) = SpriteGrid(rowStart);
        int width = (int)first.Columns * 8;
        for (int y = 0; y < bottom && rowStart < SpritesMax; y += height)
        {
            uint id = rowStart;
            for (int x = 0; x < right && id < SpritesMax; x += width)
            {
                var (grid, _) = SpriteGrid(id);
                uint sprite = s_sprites + (id * s_spriteSize);
                int fromX = Math.Max(left - x, 0), fromY = Math.Max(top - y, 0), toX = Math.Min(right - x, width), toY = Math.Min(bottom - y, height);
                if (fromX < toX && fromY < toY && color >= 0)
                {
                    canvas.Fill(grid, fromX, fromY, toX - fromX, toY - fromY, color);
                }
                else if (fromX < toX && fromY < toY)
                {
                    uint picture = source != 0 ? source : Peek<ushort>(sprite + s_spriteData + SpriteSource) | ((uint)Peek<ushort>(sprite + s_spriteData + SpriteSource + 2) << 16);
                    TellMade(picture, grid.Columns * ((uint)height / 8) * 32);
                    canvas.Copy(grid with { Address = picture }, grid, new PixelCopy(fromX, fromY, fromX, fromY, toX - fromX, toY - fromY), -1);
                }

                id = right > width ? Peek<ushort>(sprite + s_spriteData + SpriteNextX) : (uint)SpritesMax;
            }

            rowStart = bottom > height ? Peek<ushort>(s_sprites + (rowStart * s_spriteSize) + s_spriteData + SpriteNextY) : (uint)SpritesMax;
        }
    }

    private void HookUnpacking()
    {
        foreach (string unpack in (string[])["DecompressDataWithHeaderWram", "DecompressDataWithHeaderVram"])
        {
            _functions.Wrap(unpack, (context, next) =>
            {
                uint source = context.Argument(0), destination = context.Argument(1);
                next();
                t_lastUnpacked = default;
                if (s_book is { } book && Guest.Memory.IsGameData(source, 8) && _functions.Call(context, "GetDecompressedDataSize", source).Value is > 0 and <= 0x40000 and var size)
                {
                    book.AddUnpacked(source, -1, destination, (int)size);
                    t_lastUnpacked = (destination, (int)size);
                }
            });
        }

        if (!_functions.Exists("RlFastUncomp"))
        {
            return;
        }

        // One frame of an animated picture, such as a Pokémon's icon
        _functions.Wrap("RlFastUncomp", (context, next) =>
        {
            uint source = context.Argument(0), destination = context.Argument(1), frame = context.Argument(2), size = (ushort)context.Argument(3);
            next();
            s_book?.AddUnpacked(source, (int)frame, destination, (int)size);
        });
    }

    private void HookPokedex(ExpansionGame game)
    {
        uint species = game.Symbols.Address("gSpeciesInfo");
        On("DrawFootprint", (context, book, _) =>
        {
            uint footprint = SpeciesInfoView.ElementAt(species, (int)context.Argument(1) & 0xFFFF).Footprint;
            for (uint i = 0; i < 4 && footprint != 0; i++)
            {
                book.Add(book.Bits(footprint + (i * 8), 2));
            }
        });

        // A cry's sound wave is drawn a column at a time, from the last point's height to this one's
        uint cryScreen = game.Symbols.Address("sDexCryScreen"), cryTiles = game.Symbols.Address("sCryWaveformWindowTiledata");
        uint offsets = game.Symbols.Address("sWaveformOffsets"), colors = game.Symbols.Address("sWaveformColor");
        On("DrawWaveformSegment", (context, _, canvas) =>
        {
            uint position = context.Argument(0) & 0xFF, half = position & 1;
            int height = Math.Min((int)((((context.Argument(1) & 0xFF) + 127) * 256 & 0xFFFF) / 1152.0), 55);
            int previous = Peek<byte>(Peek<uint>(cryScreen) + CryPreviousY), step = height > previous ? -1 : 1, y = height;
            var tiles = new TileGrid(Peek<uint>(cryTiles), 1);
            do
            {
                int at = Peek<ushort>(offsets + ((position & 7) * 144) + ((uint)y * 2)) + ((int)(position >> 3) * 32);
                int color = Peek<byte>(colors + (half * 16) + (uint)(((y / 3) - 1) & 0xF)) >> (int)(half * 4);
                canvas.Fill(tiles, ((at & 3) * 2) + (int)half, at / 4, 1, 1, color);
                y += step;
            }
            while (step < 0 ? y > previous : y < previous);
        });
    }

    private static (TileGrid Grid, int Width, int Height) Bitmap(uint bitmap)
    {
        int width = Peek<ushort>(bitmap + 4), height = Peek<ushort>(bitmap + 6);
        return (new TileGrid(Peek<uint>(bitmap), (uint)(width + 7) / 8), width, height);
    }

    private static (TileGrid Grid, int Height) WindowGrid(uint id)
    {
        uint window = s_windows + (Math.Min(id & 0xFF, WindowsMax - 1) * WindowStride);
        return (new TileGrid(Peek<uint>(window + WindowTileData), Peek<byte>(window + WindowWidth)), Peek<byte>(window + WindowHeight) * 8);
    }

    private static (TileGrid Grid, int Height) SpriteGrid(uint id)
    {
        uint sprite = s_sprites + (Math.Min(id & 0xFF, SpritesMax - 1) * s_spriteSize);
        int size = ((Peek<ushort>(sprite) >> 14) << 2) | (Peek<ushort>(sprite + 2) >> 14);
        return (new TileGrid(ObjectVram + ((Peek<ushort>(sprite + 4) & 0x3FFu) * 32), SpriteWidths[size]), SpriteHeights[size] * 8);
    }

    // Reading this way costs the game no time, so a game with a viewer runs as one without
    private static T Peek<T>(uint address) where T : unmanaged => Guest.Memory.Peek<T>(address);

    private sealed partial class Unpacker(IGameFunctions functions, ExpansionGame game, GuestContext context) : IGameUnpacker
    {
        private const uint LargestPicture = 0x40000;

        // REG_SOUNDCNT_H, and its bits that empty the queues of the two halves of the sound (gba/io_reg.h)
        private const uint SoundControl = 0x04000082;
        private const ushort ResetBothHalves = 0x8800;

        // Asking the game for more memory than its heap has stops it
        private readonly long _largest = Math.Min(LargestPicture, game.Layout.Constants.GetValueOrDefault("HEAP_SIZE", LargestPicture));

        public void PassFrame() => functions.Call(context, "VBlankIntrWait");

        public byte[] Unpack(uint source, int frame)
        {
            if (frame >= 0 && !functions.Exists("RlFastUncomp"))
            {
                throw new InvalidDataException("This game has no pictures with frames.");
            }

            uint size = frame < 0 ? functions.Call(context, "GetDecompressedDataSize", source).Value : (Peek<byte>(source) + 1u) * 32;
            if (size == 0 || size > _largest)
            {
                throw new InvalidDataException($"The picture at {source:X8} has an impossible size.");
            }

            // Room for this picture alone, because many hacks' heaps are smaller than LargestPicture
            uint buffer = functions.Call(context, "Alloc_", size, 0).Value;
            if (buffer == 0)
            {
                throw new InvalidDataException($"The game has no memory left for the picture at {source:X8}.");
            }

            byte[] picture = new byte[size];
            try
            {
                if (frame < 0)
                {
                    functions.Call(context, "DecompressDataWithHeaderWram", source, buffer);
                }
                else
                {
                    functions.Call(context, "RlFastUncomp", source, buffer, (uint)frame, size);
                }

                context.ReadBytes(buffer, picture);
            }
            finally
            {
                functions.Call(context, "Free", buffer);
            }

            // The sound hardware played on meanwhile, and its two halves may have drifted apart: both start again together
            context.Write16(SoundControl, (ushort)(context.Read16(SoundControl) | ResetBothHalves));
            return picture;
        }
    }
}
