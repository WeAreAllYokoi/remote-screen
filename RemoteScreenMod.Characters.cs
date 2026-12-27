using System.Text;
using ADMG101.ModApi.Rendering;
using ADMG101.ModApi.Symbols;
using EmeraldExpansion.Sdk;
using EmeraldExpansion.Sdk.Data;

namespace EmeraldExpansion.Mods.RemoteScreen;

// The player's character, which the game paints from their look: recorded on a server, painted again on a player's PC.
// The same is done for pictures a mod paints in its own way, which a player's PC asks that mod to paint again.
public sealed partial class RemoteScreenMod
{
    // The first byte of how a mod says its game made a picture (ITileBook.AddMade): what the picture is.
    // A character's sprites, from the look; a picture a mod makes in its own way; a character's 64x64 picture, from the look;
    // the standing character's tiles, from the look.
    private const byte CharacterSprites = 1, ModPicture = 2, CharacterPicture = 3, StandingCharacter = 4;

    // A mod's input that is nothing, in the byte after its length: an input of no bytes is length 0
    private const byte NoInput = 0xFF;

    private const string RecordMadeKey = "record-made", MakePictureKey = "make-picture", InputsKey = "character-inputs", UseInputsKey = "use-character-inputs";
    private const string SurfMountKey = "surf-mount", PersonSpritesKey = "person-sprites", WideWalkKey = "wide-walk";

    // struct CharacterPicture and struct StandingCharacter, admg_character.h: two sets of 16 colors (head and body), then the
    // 64x64 tiles; the standing character's are 16 colors, then three frames of 16x32. Neither struct is in this build's
    // layout, so its size and its tiles' place come from the header, as the character sprites' size already does.
    private const int PaletteBytes = 16 * 2, TileBytes = 32, PictureTilesSize = 64 * 64 / 2, StandingTilesSize = 3 * 16 * 32 / 2;
    private const int CharacterPictureSize = (2 * PaletteBytes) + PictureTilesSize, CharacterPictureTiles = 2 * PaletteBytes;
    private const int StandingCharacterSize = PaletteBytes + StandingTilesSize, StandingCharacterTiles = PaletteBytes;

    // struct MemBlock, malloc.h: the header right before allocated memory, whose size is 16 bytes before that memory
    private const uint BlockSizeBefore = 16;

    private static int s_characterSprites = -1;
    private static IModProviders? s_providers;
    private static int s_pictureSize = CharacterPictureSize, s_pictureTiles = CharacterPictureTiles, s_pictureTilesSize = PictureTilesSize;
    private static int s_standingSize = StandingCharacterSize, s_standingTiles = StandingCharacterTiles, s_standingTilesSize = StandingTilesSize;

    // A mod that was told once why what it makes can't be told to a player's PC
    private static readonly HashSet<string> s_tooLong = new(StringComparer.Ordinal), s_noRoom = new(StringComparer.Ordinal);

    // What this frame's game has made so far and the book may not have been told
    [ThreadStatic] private static List<MadePicture>? t_made;

    // The first byte of how a mod says its game made a picture, and what the rest says after it
    private void HookCharacters(ExpansionGame game)
    {
        (s_pictureSize, s_pictureTiles, s_pictureTilesSize) = Measured(game, "CharacterPicture", CharacterPictureSize, CharacterPictureTiles, PictureTilesSize);
        (s_standingSize, s_standingTiles, s_standingTilesSize) = Measured(game, "StandingCharacter", StandingCharacterSize, StandingCharacterTiles, StandingTilesSize);

        // A character the game paints from a look: told to the book later (TellMade), after every mod that wraps the same function
        // has had its say about the sprites
        _functions.Wrap("ADMG_DrawCharacterSprites", (context, next) =>
        {
            uint look = context.Argument(0), sprites = context.Argument(1);
            next();
            if (s_book is not null && look != 0 && sprites != 0 && CharacterSpritesSize(_functions, context) is > 0 and var size)
            {
                Made(How(CharacterSprites, context, look), sprites, size);
            }
        });

        // The 64x64 picture that the booth, the Trainer Card and other screens show. Where the game splits it into the head and
        // the body, each half has whole pieces of it, so telling the picture covers both.
        _functions.Wrap("ADMG_DrawCharacterPicture", (context, next) =>
        {
            uint look = context.Argument(0), picture = context.Argument(1);
            next();
            if (s_book is not null && look != 0 && picture != 0)
            {
                Made(How(CharacterPicture, context, look), picture + (uint)s_pictureTiles, s_pictureTilesSize);
            }
        });

        // A picture freed before the frame ends has been copied to where it's shown: this is the last moment to read it
        _functions.Hook("Free", context =>
        {
            uint block = context.Argument(0);
            if (t_made is { Count: > 0 } pictures && block != 0)
            {
                uint size = Peek<uint>(block - BlockSizeBefore);
                TellMade(block, size);
                pictures.RemoveAll(picture => picture.Overlaps(block, size));
            }
        });

        // The 16x16 head that maps show: the 4 pieces of the first walking frame from its second row on, with the pixels beside
        // the neck cleared, written straight to the sprite
        _functions.Wrap("ADMG_ShowPlayerIconOnSprite", (context, next) =>
        {
            uint sprite = context.Argument(0);
            next();
            if (s_book is { } book)
            {
                TellMade();
                var walk = new TileGrid(_functions.Call(context, "ADMG_GetPlayerCharacterSprites").Value + PaletteBytes, 2);
                var (icon, _) = SpriteGrid(sprite);
                for (int piece = 0; piece < 4; piece++)
                {
                    AddCut(context, book, walk.At(piece & 1, (piece >> 1) + 1), icon.At(piece & 1, piece >> 1));
                }
            }
        });

        // The small character the booth turns around
        _functions.Wrap("ADMG_DrawStandingCharacter", (context, next) =>
        {
            uint look = context.Argument(0), standing = context.Argument(1);
            next();
            if (s_book is not null && look != 0 && standing != 0)
            {
                Made(How(StandingCharacter, context, look), standing + (uint)s_standingTiles, s_standingTilesSize);
            }
        });
    }

    // Where a struct's tiles start and how many there are: from the build's layout when it measures the struct, from the
    // header otherwise, as its size is
    private static (int Size, int TilesOffset, int TilesSize) Measured(ExpansionGame game, string name, int size, int tilesOffset, int tilesSize)
    {
        if (!game.Layout.Structs.TryGetValue(name, out var layout))
        {
            return (size, tilesOffset, tilesSize);
        }

        return layout.TryGetField("tiles", out var tiles) ? (layout.Size, tiles.Offset, tiles.Size) : (layout.Size, tilesOffset, tilesSize);
    }

    // What a picture made from a look says: its kind, the look, then what every mod that paints it needs besides
    private static byte[] How(byte kind, GuestContext context, uint look)
    {
        byte[] bytes = new byte[CharacterLookView.StructSize];
        context.ReadBytes(look, bytes);
        var how = new List<byte>(ITileBook.MaxHow) { kind };
        how.AddRange(bytes);
        AddInputs(how, context);
        return [.. how];
    }

    // Every mod painting a character from more than its look says what it needs: its id, then those bytes, each after its
    // length. One whose inputs don't fit in a how is left out, and said so once.
    private static void AddInputs(List<byte> how, GuestContext context)
    {
        if (s_providers is null)
        {
            return;
        }

        foreach (var key in s_providers.KeyedKeys<Func<GuestContext, byte[]?>>()
            .Where(key => key.Name == InputsKey)
            .OrderBy(key => key.Namespace, StringComparer.Ordinal))
        {
            if (!s_providers.TryGetKeyed<Func<GuestContext, byte[]?>>(key, out var inputs, out _))
            {
                continue;
            }

            byte[]? bytes = inputs(context);
            byte[] id = Encoding.UTF8.GetBytes(key.Namespace);
            if (how.Count + 1 + id.Length + 1 + (bytes?.Length ?? 0) > ITileBook.MaxHow)
            {
                WarnOnce(s_noRoom, key.Namespace, $"The {key.Namespace} mod's inputs don't fit in how a character's picture is made, so players' PCs will paint it without them.");
                continue;
            }

            how.Add((byte)id.Length);
            how.AddRange(id);
            how.Add(bytes is null ? NoInput : (byte)bytes.Length);
            if (bytes is not null)
            {
                how.AddRange(bytes);
            }
        }
    }

    /// <summary>A mod painting a character from more than its look: how to put back what it needs, and those bytes.</summary>
    internal readonly record struct CharacterInput(Action<GuestContext, byte[]?> Use, byte[]? Bytes);

    /// <summary>Where this mod says what players' PCs couldn't draw, or null before it has loaded.</summary>
    internal static ModLog? Log => s_log;

    // Every mod a character was painted with besides its look, each after its id's length and its input's length; null if the
    // bytes aren't that
    internal static List<(string ModId, byte[]? Bytes)>? ReadInputs(ReadOnlySpan<byte> block)
    {
        var inputs = new List<(string ModId, byte[]? Bytes)>();
        for (int at = 0; at < block.Length;)
        {
            int idLength = block[at++];
            if (idLength == 0 || at + idLength >= block.Length)
            {
                return null;
            }

            string modId = Encoding.UTF8.GetString(block.Slice(at, idLength));
            at += idLength;
            bool none = block[at] == NoInput;
            int length = none ? 0 : block[at];
            at++;
            if (at + length > block.Length)
            {
                return null;
            }

            inputs.Add((modId, none ? null : block.Slice(at, length).ToArray()));
            at += length;
        }

        return inputs;
    }

    // How a mod puts back what it needs while the game paints a character; null if this PC doesn't have the mod
    internal static Action<GuestContext, byte[]?>? UseInputsOf(string modId) =>
        s_providers is not null && ModKey.TryParse($"{modId}:{UseInputsKey}", out var key)
            && s_providers.TryGetKeyed<Action<GuestContext, byte[]?>>(key, out var use, out _) ? use : null;

    /// <summary>
    /// A mod's mount for a created character, in place of the game's surf Pokémon: its picture and 16 colours, or null to keep the
    /// game's; null if this PC doesn't have the mod.
    /// </summary>
    internal static Func<GuestContext, byte[]?, int, (byte[] Tiles, ushort[] Palette, int Width, int Height)?>? SurfMountOf(string modId) =>
        ProviderOf<Func<GuestContext, byte[]?, int, (byte[] Tiles, ushort[] Palette, int Width, int Height)?>>(modId, SurfMountKey);

    /// <summary>
    /// A mod's sprites around a person, each placed by how far it is from the person's feet; null if this PC doesn't have the mod.
    /// </summary>
    internal static Func<GuestContext, int, byte[]?, (int X, int Y, int Facing, bool Moving),
        IReadOnlyList<(int Dx, int Dy, int Width, int Height, int Priority, byte[] Tiles, ushort[] Palette)>>? PersonSpritesOf(string modId) =>
        ProviderOf<Func<GuestContext, int, byte[]?, (int X, int Y, int Facing, bool Moving),
            IReadOnlyList<(int Dx, int Dy, int Width, int Height, int Priority, byte[] Tiles, ushort[] Palette)>>>(modId, PersonSpritesKey);

    /// <summary>
    /// A mod's wider walking frames for a created character, read while its inputs are applied; null to keep the game's
    /// 16-wide frames, or if this PC doesn't have the mod.
    /// </summary>
    internal static Func<GuestContext, byte[]?, (byte[] Tiles, int Width, int Height, int Frames)?>? WideWalkOf(string modId) =>
        ProviderOf<Func<GuestContext, byte[]?, (byte[] Tiles, int Width, int Height, int Frames)?>>(modId, WideWalkKey);

    // One of a mod's functions, by the mod's id and the function's name, if this PC has both
    private static T? ProviderOf<T>(string modId, string name) where T : class =>
        s_providers is not null && ModKey.TryParse($"{modId}:{name}", out var key)
            && s_providers.TryGetKeyed<T>(key, out var provider, out _) ? provider : null;

    // Every mod's inputs are set before the game paints, and taken away after it, even when painting fails
    internal static T WithInputs<T>(IReadOnlyList<CharacterInput> inputs, GuestContext context, Func<T> paint)
    {
        try
        {
            foreach (var input in inputs)
            {
                input.Use(context, input.Bytes);
            }

            return paint();
        }
        finally
        {
            foreach (var input in inputs)
            {
                input.Use(context, null);
            }
        }
    }

    // A mod that paints a picture in its own way: its id and its own how, after their lengths
    private static void RecordMade(GuestContext _, string modId, byte[] how, uint address, int size)
    {
        byte[] id = Encoding.UTF8.GetBytes(modId);
        int length = 2 + id.Length + how.Length;
        if (length > ITileBook.MaxHow)
        {
            WarnOnce(s_tooLong, modId, $"The {modId} mod makes a picture in a way too long to tell a player's PC ({length} bytes, at most {ITileBook.MaxHow}); players will see nothing where it is drawn.");
            return;
        }

        var made = new List<byte>(length) { ModPicture, (byte)id.Length };
        made.AddRange(id);
        made.AddRange(how);
        Made([.. made], address, size);
    }

    private static void WarnOnce(HashSet<string> warned, string modId, string message)
    {
        lock (warned)
        {
            if (warned.Add(modId))
            {
                s_log?.Warn(message);
            }
        }
    }

    // The size of struct CharacterSprites: struct CharacterGraphics, admg_character.h, puts the palette right after the sprites.
    // Asked once: both functions first repaint the player's sheet if the save's look has changed since it was last painted.
    private static int CharacterSpritesSize(IGameFunctions functions, GuestContext context)
    {
        if (s_characterSprites < 0)
        {
            uint palette = functions.Call(context, "ADMG_GetPlayerCharacterPalette").Value;
            uint sprites = functions.Call(context, "ADMG_GetPlayerCharacterSprites").Value;
            uint size = palette - sprites;
            s_characterSprites = size is 0 or > 0x40000 ? 0 : (int)size;
        }

        return s_characterSprites;
    }

    /// <summary>A picture the game made this frame: how, and where its tiles are.</summary>
    private readonly record struct MadePicture(byte[] How, uint Address, int Size)
    {
        public bool Overlaps(uint address, uint size) => (ulong)Address < (ulong)address + size && address < (ulong)Address + (uint)Size;
    }

    private static void Made(byte[] how, uint address, int size) => (t_made ??= []).Add(new MadePicture(how, address, size));

    // Tells the book about the pictures in some memory, or all of them. Not as soon as a picture is made, because a mod that
    // wraps the same function may still change it. It has to be before the game draws part of it onto a window or a sprite, or the
    // new pieces stay unknown, and before the game frees it. Pieces copied whole can be told later, because the book knows them
    // by their pixels.
    private static void TellMade(uint address = 0, uint size = uint.MaxValue)
    {
        if (t_made is not { Count: > 0 } pictures || s_book is not { } book)
        {
            return;
        }

        // A picture painted twice in the frame holds the last look only
        var told = new HashSet<uint>();
        for (int i = pictures.Count - 1; i >= 0; i--)
        {
            var picture = pictures[i];
            if (picture.Size > 0 && picture.Overlaps(address, size) && told.Add(picture.Address))
            {
                book.AddMade(picture.How, picture.Address, picture.Size);
            }
        }
    }

    private static void FlushMade()
    {
        TellMade();
        t_made?.Clear();
    }

    // A piece that is another one with some of its pixels cleared. If any pixel changed to another color, it stays unknown.
    private static void AddCut(GuestContext context, ITileBook book, uint from, uint to)
    {
        if (book.At(from) is not { } piece)
        {
            return;
        }

        // Peek doesn't reach video memory, so these reads take the game a little time
        Span<byte> before = stackalloc byte[TileBytes], after = stackalloc byte[TileBytes];
        context.ReadBytes(from, before);
        context.ReadBytes(to, after);
        for (int pixel = 0; pixel < 64; pixel++)
        {
            int shift = (pixel & 1) * 4, color = (after[pixel / 2] >> shift) & 0xF;
            if (color == ((before[pixel / 2] >> shift) & 0xF))
            {
                continue;
            }

            if (color != 0)
            {
                return;
            }

            piece = piece.Draw(book.Flat(0), new PixelCopy(0, 0, pixel & 7, pixel >> 3, 1, 1));
        }

        book.Add(piece);
    }

    private sealed partial class Unpacker
    {
        public byte[] Make(ReadOnlySpan<byte> how)
        {
            if (how.IsEmpty)
            {
                throw Unsupported();
            }

            return how[0] switch
            {
                ModPicture => MakeModPicture(how),
                CharacterSprites => MakeCharacterSprites(how),
                CharacterPicture => MakeCharacterPicture(how),
                StandingCharacter => MakeStandingCharacter(how),
                VsLetters => MakeVsLetters(),
                SpottedPokemon => MakeSpottedPokemon(how),
                _ => throw Unsupported(),
            };
        }

        private static NotSupportedException Unsupported() => new("A picture is made in a way this mod doesn't know.");

        // A picture a mod paints in its own way, from the mod's own how
        private byte[] MakeModPicture(ReadOnlySpan<byte> how)
        {
            int idLength = how.Length > 1 ? how[1] : 0;
            if (idLength == 0 || 2 + idLength > how.Length)
            {
                throw Unsupported();
            }

            string modId = Encoding.UTF8.GetString(how.Slice(2, idLength));
            if (s_providers is null || !s_providers.TryGetKeyed<Func<GuestContext, byte[], byte[]>>(KeyOf(modId, MakePictureKey), out var make, out _))
            {
                throw new NotSupportedException($"The {modId} mod makes this picture, and it isn't here.");
            }

            return make(context, how[(2 + idLength)..].ToArray());
        }

        private byte[] MakeCharacterSprites(ReadOnlySpan<byte> how)
        {
            var (look, inputs) = ReadCharacter(how);
            int size = CharacterSpritesSize(functions, context);
            if (size == 0)
            {
                throw Unsupported();
            }

            return WithInputs(inputs, context, () =>
            {
                uint lookAt = Alloc((uint)CharacterLookView.StructSize), spritesAt = Alloc((uint)size);
                if (lookAt == 0 || spritesAt == 0)
                {
                    Free(lookAt, spritesAt);
                    throw new InvalidDataException("The game has no room to make a character's sprites.");
                }

                try
                {
                    context.WriteBytes(lookAt, look);
                    functions.Call(context, "ADMG_DrawCharacterSprites", lookAt, spritesAt);
                    return Read(spritesAt, size);
                }
                finally
                {
                    Free(lookAt, spritesAt);
                }
            });
        }

        // The 64x64 picture's tiles, the head and the body together
        private byte[] MakeCharacterPicture(ReadOnlySpan<byte> how)
        {
            var (look, inputs) = ReadCharacter(how);
            return WithInputs(inputs, context, () =>
            {
                uint lookAt = Alloc((uint)CharacterLookView.StructSize), pictureAt = Alloc((uint)s_pictureSize);
                if (lookAt == 0 || pictureAt == 0)
                {
                    Free(lookAt, pictureAt);
                    throw new InvalidDataException("The game has no room to make a character's picture.");
                }

                try
                {
                    context.WriteBytes(lookAt, look);
                    functions.Call(context, "ADMG_DrawCharacterPicture", lookAt, pictureAt);
                    return Read(pictureAt + (uint)s_pictureTiles, s_pictureTilesSize);
                }
                finally
                {
                    Free(lookAt, pictureAt);
                }
            });
        }

        // The small character the booth turns around: its three frames of tiles
        private byte[] MakeStandingCharacter(ReadOnlySpan<byte> how)
        {
            var (look, inputs) = ReadCharacter(how);
            return WithInputs(inputs, context, () =>
            {
                uint lookAt = Alloc((uint)CharacterLookView.StructSize), standingAt = Alloc((uint)s_standingSize);
                if (lookAt == 0 || standingAt == 0)
                {
                    Free(lookAt, standingAt);
                    throw new InvalidDataException("The game has no room to make a character's picture.");
                }

                try
                {
                    context.WriteBytes(lookAt, look);
                    functions.Call(context, "ADMG_DrawStandingCharacter", lookAt, standingAt);
                    return Read(standingAt + (uint)s_standingTiles, s_standingTilesSize);
                }
                finally
                {
                    Free(lookAt, standingAt);
                }
            });
        }

        // A picture's look, then what each mod named after it needs, which must be here to paint it the same way
        private (byte[] Look, CharacterInput[] Inputs) ReadCharacter(ReadOnlySpan<byte> how)
        {
            int end = 1 + CharacterLookView.StructSize;
            if (how.Length < end)
            {
                throw Unsupported();
            }

            var parsed = ReadInputs(how[end..]) ?? throw Unsupported();
            var inputs = new List<CharacterInput>(parsed.Count);
            foreach (var (modId, bytes) in parsed)
            {
                inputs.Add(new CharacterInput(UseInputsOf(modId)
                    ?? throw new NotSupportedException($"The {modId} mod paints this character, and it isn't here."), bytes));
            }

            return (how[1..end].ToArray(), [.. inputs]);
        }

        private static ModKey KeyOf(string modId, string name) =>
            ModKey.TryParse($"{modId}:{name}", out var key) ? key : throw new NotSupportedException($"{modId} is not a mod a character's picture can be made for.");

        private uint Alloc(uint size) => functions.Call(context, "Alloc_", size, 0u).Value;

        private void Free(params uint[] addresses)
        {
            foreach (uint address in addresses)
            {
                if (address != 0)
                {
                    functions.Call(context, "Free", address);
                }
            }
        }

        private byte[] Read(uint address, int size)
        {
            byte[] picture = new byte[size];
            context.ReadBytes(address, picture);
            return picture;
        }
    }
}
