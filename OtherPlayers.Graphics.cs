using System.Text;
using ADMG101.ModApi.Symbols;
using EmeraldExpansion.Sdk;
using EmeraldExpansion.Sdk.Data;

namespace EmeraldExpansion.Mods.RemoteScreen;

internal sealed partial class OtherPlayers
{
    // struct CharacterGraphics, admg_character.h: the look and a flag, the sprites (16 colours first), the palette, the images and
    // the graphics infos. Where each one is is found in the first one the game draws (FindLayout), from the pointers the game
    // puts in it; the room it takes is a generous bound on its size, which is about 34 KB.
    private const uint GraphicsRoom = 40 * 1024;
    private const int ImagesPerGraphics = 12, NormalVariant = 0;

    // A mod's wider walking frames for a created character, split by frame and kept with its drawn graphics
    private sealed record WideWalk(byte[][] Frames, int Width, int Height);

    // A created character drawn into guest memory, and any wider walking frames a mod painted with it
    private readonly record struct DrawnCharacter(uint Graphics, WideWalk? WideWalk);

    private readonly Dictionary<(uint Info, int Image), byte[]> _tiles = [];
    private readonly Dictionary<(uint Tag, uint Data), ushort[]?> _palettes = [];
    private readonly Dictionary<string, DrawnCharacter> _characters = new(StringComparer.Ordinal);
    private readonly HashSet<string> _missingMods = new(StringComparer.Ordinal);
    private readonly int _infoSize = ObjectEventGraphicsInfoView.StructSize;
    private uint _graphicsSprites, _graphicsInfos;
    private bool _palettesReset;

    private static bool IsSpriteSize(int size) => size is 8 or 16 or 32 or 64;

    // The graphics info of a person: the game's own, or a created character's drawn here from their look and inputs, together
    // with any wider walking frames a mod made for the character on foot
    private (uint Info, WideWalk? Wide) Info(int graphicsId, Created? custom)
    {
        if (custom is { } created && Variant(graphicsId) is { } variant && Character(created) is { Graphics: not 0 } character)
        {
            return (character.Graphics + _graphicsInfos + (uint)(variant * _infoSize), variant == NormalVariant ? character.WideWalk : null);
        }

        if ((graphicsId & 0x4000) != 0)
        {
            // A Pokémon's graphics depend on its species, shininess and form: the game's own function works them out
            return (_functions.Call(_context, "GetObjectEventGraphicsInfo", (uint)graphicsId).Value, null);
        }

        return (graphicsId is >= 0 and < 0x4000 ? Peek<uint>(_graphicsPointers + ((uint)graphicsId * 4)) : 0, null);
    }

    private int? Variant(int graphicsId)
    {
        int i = Array.IndexOf(_brendan, graphicsId);
        i = i >= 0 ? i : Array.IndexOf(_may, graphicsId);
        return i >= 0 ? i : null;
    }

    // A created character's graphics, drawn by the game's own ADMG_UpdateCharacterGraphics into memory of its own, once per look
    // and inputs: the same look with another mod's items is another drawing
    private DrawnCharacter Character(Created custom)
    {
        string key = CharacterKey(custom);
        if (_characters.TryGetValue(key, out var drawn))
        {
            return drawn;
        }

        uint graphics = _functions.Call(_context, "Alloc_", GraphicsRoom, 0u).Value;
        WideWalk? wideWalk = null;
        if (graphics != 0)
        {
            uint lookAt = _functions.Call(_context, "Alloc_", (uint)custom.Look.Length, 0u).Value;
            if (lookAt == 0)
            {
                _functions.Call(_context, "Free", graphics);
                graphics = 0;
            }
            else
            {
                try
                {
                    // Not yet drawn: ADMG_UpdateCharacterGraphics draws a look over one it doesn't have
                    _context.WriteBytes(graphics, new byte[GraphicsRoom]);
                    _context.WriteBytes(lookAt, custom.Look);
                    wideWalk = RemoteScreenMod.WithInputs(InputsOf(custom), _context, () =>
                    {
                        _functions.Call(_context, "ADMG_UpdateCharacterGraphics", graphics, lookAt, 0xFFFFu);
                        return WideWalkOf(custom);
                    });
                }
                catch (Exception error)
                {
                    _functions.Call(_context, "Free", graphics);
                    graphics = 0;
                    wideWalk = null;
                    WarnOnce(":character", $"Another player's character could not be drawn: {error.Message}");
                }
                finally
                {
                    _functions.Call(_context, "Free", lookAt);
                }
            }

            if (graphics != 0 && _graphicsInfos == 0)
            {
                FindLayout(graphics);
            }

            if (graphics != 0 && _graphicsInfos == 0)
            {
                _functions.Call(_context, "Free", graphics);
                graphics = 0;
                wideWalk = null;
            }
        }

        drawn = new DrawnCharacter(graphics, wideWalk);
        _characters[key] = drawn;
        return drawn;
    }

    // Wider walking frames a mod painted while this character's inputs were applied: the mods are asked in the order their
    // inputs came in, and the first non-null answer is kept; null if none does
    private WideWalk? WideWalkOf(Created custom)
    {
        foreach (var (modId, bytes) in custom.Inputs)
        {
            if (RemoteScreenMod.WideWalkOf(modId) is not { } wideWalk)
            {
                continue;
            }

            (byte[] Tiles, int Width, int Height, int Frames)? picture;
            try
            {
                picture = wideWalk(_context, bytes);
            }
            catch (Exception error)
            {
                // One mod that can't give its wider frames leaves the character with the game's 16-wide ones
                WarnOnce(modId, $"The {modId} mod could not give wider walking frames for another player: {error.Message}");
                continue;
            }

            if (picture is not { } made)
            {
                continue;
            }

            if (made.Tiles is null || !IsSpriteSize(made.Width) || !IsSpriteSize(made.Height)
                || made.Frames <= 0 || made.Tiles.Length != (long)made.Frames * (made.Width * made.Height / 2))
            {
                WarnOnce(modId, $"The {modId} mod gives wider walking frames that can't be drawn: {made.Width}x{made.Height}, {made.Frames} frames, {made.Tiles?.Length ?? 0} bytes of tiles.");
                continue;
            }

            int frameSize = made.Width * made.Height / 2;
            byte[][] frames = new byte[made.Frames][];
            for (int i = 0; i < made.Frames; i++)
            {
                frames[i] = made.Tiles.AsSpan(i * frameSize, frameSize).ToArray();
            }

            return new WideWalk(frames, made.Width, made.Height);
        }

        return null;
    }

    private static string CharacterKey(Created custom)
    {
        var key = new StringBuilder(Convert.ToHexString(custom.Look));
        foreach (var (modId, bytes) in custom.Inputs)
        {
            key.Append('|').Append(modId).Append(':').Append(bytes is null ? "-" : Convert.ToHexString(bytes));
        }

        return key.ToString();
    }

    // The mods here that painted a character besides its look, in the order the server's mods went; one that isn't here is left
    // out, and said once, so the character is drawn from its look alone
    private RemoteScreenMod.CharacterInput[] InputsOf(Created custom)
    {
        var inputs = new List<RemoteScreenMod.CharacterInput>(custom.Inputs.Length);
        foreach (var (modId, bytes) in custom.Inputs)
        {
            if (RemoteScreenMod.UseInputsOf(modId) is { } use)
            {
                inputs.Add(new RemoteScreenMod.CharacterInput(use, bytes));
            }
            else if (_missingMods.Add(modId))
            {
                RemoteScreenMod.Log?.Warn($"The {modId} mod painted another player's character, and it isn't on this PC, so the character is drawn from its look alone.");
            }
        }

        return [.. inputs];
    }

    // Where a drawn character's parts are: its palette's data points at the sprites' colours, near the start; the images follow
    // the palette, and the first is the first walking frame, after the 16 colours; the first info's images are those. Nothing is
    // set if they aren't where that says.
    private void FindLayout(uint graphics)
    {
        for (uint palette = 0; palette + 12 <= GraphicsRoom; palette += 4)
        {
            uint sprites = Peek<uint>(graphics + palette) - graphics, images = palette + 8;
            if (sprites is < 16 or >= 64 || Peek<uint>(graphics + images) != graphics + sprites + 32)
            {
                continue;
            }

            uint infos = images + (uint)(CharacterGraphics.Length * ImagesPerGraphics * SpriteFrameImageView.StructSize);
            for (uint at = infos; at < infos + 16 && at + (CharacterGraphics.Length * _infoSize) <= GraphicsRoom; at += 4)
            {
                if (new ObjectEventGraphicsInfoView(graphics + at).Images == graphics + images)
                {
                    (_graphicsSprites, _graphicsInfos) = (sprites, at);
                    return;
                }
            }
        }
    }

    private byte[]? Tiles(ObjectEventGraphicsInfoView graphics, int image, int size)
    {
        uint images = graphics.Images;
        if (_tiles.TryGetValue((images, image), out byte[]? tiles))
        {
            return tiles;
        }

        // As the game copies a frame (RequestSpriteFrameImageCopy, LoadSheetGraphicsInfo): a sheet packed whole, frames packed one
        // by one, or frames as they are; "relative frames" are all in the first image's data, one after another
        var first = new SpriteFrameImageView(images);
        var own = new SpriteFrameImageView(images + ((uint)image * (uint)SpriteFrameImageView.StructSize));
        switch (graphics.CompressionMode)
        {
            case 2:
                byte[] sheet = _unpack.Unpack(first.Data, -1);
                tiles = (image + 1) * size <= sheet.Length ? sheet.AsSpan(image * size, size).ToArray() : null;
                break;
            case 1:
                byte[] unpacked = first.RelativeFrames ? _unpack.Unpack(first.Data, image) : _unpack.Unpack(own.Data, 0);
                tiles = unpacked.Length >= size ? unpacked[..size] : null;
                break;
            default:
                uint data = first.RelativeFrames ? first.Data + (uint)(first.Size * image) : own.Data;
                tiles = data == 0 ? null : Read(data, size);
                break;
        }

        if (tiles is not null)
        {
            _tiles[(images, image)] = tiles;
        }

        return tiles;
    }

    private ushort[]? Palette(int tag, int graphicsId, Created? custom, uint info)
    {
        if (custom is { } created && _graphicsInfos != 0 && Character(created).Graphics != 0 && tag != _dynamicPalette && Variant(graphicsId) is { } variant && variant != 4)
        {
            // The created character's own colours, at the start of its sprites
            uint character = info - _graphicsInfos - (uint)(variant * _infoSize);
            return PaletteData(character + _graphicsSprites);
        }

        if (tag == _dynamicPalette && (graphicsId & 0x4000) != 0)
        {
            // LoadDynamicFollowerPalette: the species' own colours, shiny or not
            int species = graphicsId & ~(7 << 12);
            var speciesInfo = SpeciesInfoView.ElementAt(_speciesInfo, species);
            bool shiny = (graphicsId & 0x2000) != 0, female = (graphicsId & 0x1000) != 0;
            uint data = (shiny, female) switch
            {
                (true, true) when speciesInfo.OverworldShinyPaletteFemale != 0 => speciesInfo.OverworldShinyPaletteFemale,
                (false, true) when speciesInfo.OverworldPaletteFemale != 0 => speciesInfo.OverworldPaletteFemale,
                (true, _) => speciesInfo.OverworldShinyPalette,
                _ => speciesInfo.OverworldPalette,
            };
            return data == 0 ? null : PaletteData(data);
        }

        // The game's own lookup, which knows mods' palettes too: load it, read it, and give its slot back
        if (_palettes.TryGetValue(((uint)tag, 0), out var palette))
        {
            return palette;
        }

        ResetPalettes();
        uint slot = _functions.Call(_context, "LoadObjectEventPalette", (uint)tag).Value & 0xFF;
        palette = null;
        if (slot < 16)
        {
            palette = PaletteData(_palettesUnfaded + ((256 + (slot * 16)) * 2));
            _functions.Call(_context, "FreeSpritePaletteByTag", (uint)tag);
        }
        else
        {
            // No sprite palette was free for it: not remembered, so that a later picture asks again instead of the mount being
            // left out for the rest of the session
            return null;
        }

        _palettes[((uint)tag, 0)] = palette;
        return palette;
    }

    private void ResetPalettes()
    {
        if (!_palettesReset)
        {
            _palettesReset = true;
            _functions.Call(_context, "FreeAllSpritePalettes");
        }
    }

    private ushort[] PaletteData(uint address)
    {
        if (_palettes.TryGetValue((0, address), out var palette) && palette is not null)
        {
            return palette;
        }

        palette = new ushort[16];
        for (uint i = 0; i < 16; i++)
        {
            palette[i] = (ushort)(Peek<ushort>(address + (i * 2)) & 0x7FFF);
        }

        _palettes[(0, address)] = palette;
        return palette;
    }

    private byte[] Read(uint address, int size)
    {
        byte[] bytes = new byte[size];
        _context.ReadBytes(address, bytes);
        return bytes;
    }

    private static T Peek<T>(uint address) where T : unmanaged => Guest.Memory.Peek<T>(address);
}
