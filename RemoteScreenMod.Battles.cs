using System.Buffers.Binary;
using ADMG101.ModApi.Rendering;
using ADMG101.ModApi.Symbols;
using EmeraldExpansion.Sdk;

namespace EmeraldExpansion.Mods.RemoteScreen;

// The pictures the game works out for a link battle's opening, and the spots it draws on a Pokémon such as Spinda
public sealed partial class RemoteScreenMod
{
    // More kinds of picture (see CharacterSprites): the outlined VS letters, and a Pokémon's front picture with its spots
    private const byte VsLetters = 5, SpottedPokemon = 6;

    // admg_battle_intro.c: where the opening keeps its pieces, in the second block of background pieces; admg_battle_intro.h: its
    // style for team battles. They are constants in the source, so no symbol gives them.
    private const uint OpeningTiles = 0x06004000;
    private const int FrameBalls = 1, Balls = 32, BallCount = 4, Disc = 64, DiscCount = 16, TeamStyle = 2;

    // battle_bg.c: the V's 64x64 pixels, then the S's, and the tag their sprites share
    private const int VsLettersSize = 0x1000, VsLettersTag = 10000, LetterRows = 64;

    // A spotted picture's how: its kind, the species, the personality that places the spots, then the picture's size
    private const int SpottedHowSize = 1 + 2 + 4 + 2;

    // The spots are drawn on two frames, whatever the picture's size (pokemon_spots.c)
    private const int TwoFrames = 2 * 64 * 64 / 2;

    // Where the game last unpacked a picture to, and its size
    [ThreadStatic] private static (uint Address, int Size) t_lastUnpacked;

    private void HookBattles(ExpansionGame game)
    {
        if (_functions.Exists("ADMG_StartBattleIntro") && _functions.Exists("ADMG_ShowVsLetters"))
        {
            HookOpening(game.Symbols.Address("gADMG_BattleIntro"));
        }

        if (!_functions.Exists("DrawPokemonSpotsBothFrames") || !_functions.Exists("LoadSpecialPokePic"))
        {
            return;
        }

        _functions.Wrap("DrawPokemonSpotsBothFrames", (context, next) =>
        {
            uint personality = context.Argument(0), species = context.Argument(1), picture = context.Argument(2);
            next();
            if (s_book is not null && t_lastUnpacked is var (address, size) && address == picture && size is > 0 and <= ushort.MaxValue)
            {
                byte[] how = new byte[SpottedHowSize];
                how[0] = SpottedPokemon;
                BinaryPrimitives.WriteUInt16LittleEndian(how.AsSpan(1), (ushort)species);
                BinaryPrimitives.WriteUInt32LittleEndian(how.AsSpan(3), personality);
                BinaryPrimitives.WriteUInt16LittleEndian(how.AsSpan(7), (ushort)size);
                Made(how, picture, size);
            }
        });
    }

    // The functions that make these pictures can be inside the two hooked here, where the compiler puts them
    private void HookOpening(uint opening)
    {
        _functions.Wrap("ADMG_StartBattleIntro", (context, next) =>
        {
            next();
            if (s_book is not { } book)
            {
                return;
            }

            if (Peek<byte>(opening) == TeamStyle)
            {
                // The frame's balls without their white corners
                for (uint ball = 0; ball < BallCount; ball++)
                {
                    AddCut(context, book, OpeningTile(FrameBalls + ball), OpeningTile(Balls + ball));
                }

                return;
            }

            for (uint piece = 0; piece < DiscCount; piece++)
            {
                AddTwoColors(context, book, OpeningTile(Disc + piece));
            }
        });

        _functions.Wrap("ADMG_ShowVsLetters", (context, next) =>
        {
            next();
            if (s_book is { } book && _functions.Call(context, "GetSpriteTileStartByTag", VsLettersTag).Value is < 0x400 and var tile)
            {
                book.AddMade([VsLetters], ObjectVram + (tile * TileBytes), VsLettersSize);
            }
        });
    }

    private static uint OpeningTile(uint tile) => OpeningTiles + (tile * TileBytes);

    // A piece of one color with a shape of another on it, as rows of the second drawn on the first. A piece with more colors
    // is a picture, which a server never sends, so it stays unknown.
    private static void AddTwoColors(GuestContext context, ITileBook book, uint address)
    {
        Span<byte> bytes = stackalloc byte[TileBytes];
        context.ReadBytes(address, bytes);
        int below = bytes[0] & 0xF, above = below;
        var piece = book.Flat(below);
        for (int y = 0; y < 8; y++)
        {
            uint row = BinaryPrimitives.ReadUInt32LittleEndian(bytes[(y * 4)..]);
            for (int x = 0; x < 8;)
            {
                int color = ColorAt(row, x), end = x + 1;
                while (end < 8 && ColorAt(row, end) == color)
                {
                    end++;
                }

                if (color != below)
                {
                    if (above != below && color != above)
                    {
                        return;
                    }

                    above = color;
                    piece = piece.Draw(book.Flat(color), new PixelCopy(x, y, x, y, end - x, 1));
                }

                x = end;
            }
        }

        book.Add(piece);

        static int ColorAt(uint row, int x) => (int)(row >> (x * 4)) & 0xF;
    }

    private sealed partial class Unpacker
    {
        // OutlineVsLetters, battle_bg.c: color 1 goes on the empty pixels up to two away from a letter
        private byte[] MakeVsLetters()
        {
            byte[] letters = Unpack(game.Symbols.Address("gVsLettersGfx"), -1);
            if (letters.Length != VsLettersSize)
            {
                throw Unsupported();
            }

            byte[] outlined = new byte[VsLettersSize];
            for (int row = 0; row < 2 * LetterRows; row++)
            {
                int letter = row / LetterRows, y = row % LetterRows;
                for (int x = 0; x < 8; x++)
                {
                    uint around = 0;
                    for (int near = y - 2; near <= y + 2; near++)
                    {
                        uint left = Pixels(letter, x - 1, near), middle = Pixels(letter, x, near), right = Pixels(letter, x + 1, near);
                        around |= middle | (middle << 4) | (middle >> 4) | (middle << 8) | (middle >> 8)
                            | (left >> 28) | (left >> 24) | (right << 28) | (right << 24);
                    }

                    uint inside = Pixels(letter, x, y);
                    BinaryPrimitives.WriteUInt32LittleEndian(outlined.AsSpan(PlaceOf(letter, x, y)), inside | (around & ~inside & 0x11111111));
                }
            }

            return outlined;

            // A row's eight pixels from a piece, or none outside the letter
            uint Pixels(int letter, int x, int y) => x is < 0 or > 7 || y is < 0 or >= LetterRows ? 0
                : BinaryPrimitives.ReadUInt32LittleEndian(letters.AsSpan(PlaceOf(letter, x, y)));

            static int PlaceOf(int letter, int x, int y) => ((((letter * 8) + (y / 8)) * 8) + x) * TileBytes + (y % 8 * 4);
        }

        // The game unpacks the picture and draws the spots itself
        private byte[] MakeSpottedPokemon(ReadOnlySpan<byte> how)
        {
            if (how.Length != SpottedHowSize || !functions.Exists("LoadSpecialPokePic"))
            {
                throw Unsupported();
            }

            uint species = BinaryPrimitives.ReadUInt16LittleEndian(how[1..]), personality = BinaryPrimitives.ReadUInt32LittleEndian(how[3..]);
            int size = BinaryPrimitives.ReadUInt16LittleEndian(how[7..]), room = Math.Max(size, TwoFrames);
            if (room > _largest)
            {
                throw new InvalidDataException("A Pokémon's picture has an impossible size.");
            }

            uint pictureAt = Alloc((uint)room);
            if (pictureAt == 0)
            {
                throw new InvalidDataException("The game has no room to make a Pokémon's picture.");
            }

            try
            {
                functions.Call(context, "LoadSpecialPokePic", pictureAt, species, personality, 1u);
                return Read(pictureAt, size);
            }
            finally
            {
                Free(pictureAt);
            }
        }
    }
}
