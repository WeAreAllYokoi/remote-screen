using ADMG101.ModApi.Rendering;
using ADMG101.ModApi.Symbols;
using EmeraldExpansion.Sdk;
using EmeraldExpansion.Sdk.Data;

namespace EmeraldExpansion.Mods.RemoteScreen;

/// <summary>
/// Other players around a player, drawn on the player's PC from its own ROM, as Emerald draws its own people: their character
/// (Brendan, May or one they put together), their follower, the surf Pokémon under them and the tall grass over their feet. The
/// server says where each one is and how they look (the player-positions mod's appearance), and where the camera is; this
/// walks them from tile to tile and plays their animations. Runs on this PC's game's thread, which the server's game has taken
/// over, so it can use the game's own functions to unpack pictures, load palettes and draw characters.
/// </summary>
internal sealed partial class OtherPlayers
{
    /// <summary>
    /// The tint the server's game had for the picture: its <c>gTimeBlend</c>, and the colours of its weather, <c>gWeatherPtr-&gt;colorMapIndex</c>.
    /// </summary>
    public readonly record struct TimeTint(uint Blend0, uint Blend1, int Weight, sbyte WeatherColors = 0, ushort Daylight = 0);

    /// <summary>
    /// A sprite to add to the picture: where, how big, its OAM priority, mirrored or not, the row it stands on, 4bpp tiles, 16
    /// colours, and whether it is drawn semi-transparent as the picture's own blend sets out.
    /// </summary>
    public readonly record struct Shown(int X, int Y, int Width, int Height, int Priority, bool FlipX, int Bottom, byte[] Tiles, ushort[] Palette, bool SemiTransparent = false);

    // A sprite and whether it goes behind every other added sprite of its priority: the game creates a surf Pokémon with
    // subpriority 150 (FldEff_SurfBlob) and a person's shadow with OW_OBJECT_SUBPRIORITY + 1 (FldEff_Shadow), past every
    // person's, so they stay behind them however tall their picture is
    private readonly record struct Piece(Shown Sprite, bool Behind);

    /// <summary>A person's tile, which way they face and how they travel, as the server sends them.</summary>
    public readonly record struct Spot(uint Map, short X, short Y, byte Elevation, byte Facing, byte Travel);

    private readonly record struct Origin(int CornerX, int CornerY, int Bob);

    // sElevationToPriority, event_object_movement.c
    private static readonly byte[] ElevationPriority = [2, 2, 2, 2, 1, 2, 1, 2, 1, 2, 1, 2, 1, 0, 0, 2];

    // Brendan's and May's graphics in the order of a created character's (CHARACTER_GFX_*, admg_character.h)
    private static readonly string[] CharacterGraphics = ["NORMAL", "MACH_BIKE", "ACRO_BIKE", "SURFING", "UNDERWATER", "FIELD_MOVE", "FISHING", "WATERING", "DECORATING"];

    // struct SpriteTemplate, sprite.h: two 32-bit tags, then the OAM, animations and images
    private const uint TemplateOam = 8, TemplateAnims = 12, TemplateImages = 16;

    // SHADOW_SIZE_* (constants/event_objects.h): the graphics info's 2-bit shadow size, where the fourth value means no shadow
    private const int ShadowNone = 3;

    // A sprite palette tag no graphic of the game's has. It's below 0x8000 because the time of day and the weather skip tags from there up
    private const uint WeatherTag = 0x7F50;
    private static readonly string[] WeatherFunctions = ["ApplyWeatherColorMapToPals", "AllocSpritePalette", "FreeSpritePaletteByTag", "ResetPreservedPalettesInWeather"];

    private const int Surfing = 4;
    private const int Diving = 5;
    private const int LeftForFrames = 2;

    private readonly IGameFunctions _functions;
    private readonly GuestContext _context;
    private readonly ExpansionGame _game;
    private readonly IGameUnpacker _unpack;
    private readonly Dictionary<int, Person> _people = [];
    private readonly Dictionary<int, (Person Person, int Frames)> _leaving = [];
    private readonly Dictionary<uint, MapShape?> _maps = [];
    private readonly Dictionary<int, int> _stepFrames = [];
    private readonly HashSet<int> _jumps = [];
    private readonly int[] _brendan, _may;
    private readonly int _tallGrass, _longGrass, _dynamicPalette, _characterSurfPalette;
    private readonly uint _graphicsPointers, _speciesInfo, _palettesUnfaded, _surfBlob, _characterSurfBlob, _tallGrassTemplate, _longGrassTemplate;
    private readonly uint _fieldEffectPalette1;
    private readonly bool _hasWeather;
    private readonly uint _palettesFaded, _timeBlend, _weatherColors, _currentMapType;
    private readonly uint[] _shadowTemplates;
    private readonly uint _shadowOffsets, _fogPalette, _underground;
    private readonly uint? _vanillaShadowsTag;
    private readonly Dictionary<uint, bool> _mapsHaveShadows = [];
    private readonly Dictionary<int, bool> _noShadowGround = [];
    private bool _vanillaShadows, _noShadows;
    private long _frame;

    public OtherPlayers(ExpansionGame game, IGameFunctions functions, GuestContext context, IGameUnpacker unpack)
    {
        (_game, _functions, _context, _unpack) = (game, functions, context, unpack);
        var symbols = game.Symbols;
        _graphicsPointers = symbols.Address("gObjectEventGraphicsInfoPointers");
        _speciesInfo = symbols.Address("gSpeciesInfo");
        _palettesUnfaded = symbols.Address("gPlttBufferUnfaded");
        _surfBlob = symbols.Address("gFieldEffectObjectTemplate_SurfBlob");
        _characterSurfBlob = symbols.TryGetAddress("gCharacterSurfBlobTemplate", out uint blob) ? blob : _surfBlob;
        _tallGrassTemplate = symbols.Address("gFieldEffectObjectTemplate_TallGrass");
        _longGrassTemplate = symbols.Address("gFieldEffectObjectTemplate_LongGrass");
        _fieldEffectPalette1 = symbols.Address("gSpritePalette_GeneralFieldEffect1");

        // The shadows the game draws under its people, sShadowEffectTemplateIds and gShadowVerticalOffsets: the four templates by
        // shadow size (small, medium, large, extra large) and the fog palette the templates take their colors from. One the build
        // doesn't have is left out of the picture, not fatal
        static uint Symbol(IGameSymbols table, string name) => table.TryGetAddress(name, out uint at) ? at : 0;
        _shadowTemplates =
        [
            Symbol(symbols, "gFieldEffectObjectTemplate_ShadowSmall"),
            Symbol(symbols, "gFieldEffectObjectTemplate_ShadowMedium"),
            Symbol(symbols, "gFieldEffectObjectTemplate_ShadowLarge"),
            Symbol(symbols, "gFieldEffectObjectTemplate_ShadowExtraLarge"),
        ];
        _shadowOffsets = Symbol(symbols, "gShadowVerticalOffsets");
        _fogPalette = Symbol(symbols, "gFogPalette");

        // The same for the weather's colours: without one of these, other players keep the time of day's
        _palettesFaded = Symbol(symbols, "gPlttBufferFaded");
        _timeBlend = Symbol(symbols, "gTimeBlend");
        uint weather = Symbol(symbols, "gWeather"), mapHeader = Symbol(symbols, "gMapHeader");
        _hasWeather = _palettesFaded != 0 && _timeBlend != 0 && weather != 0 && mapHeader != 0
            && game.Layout.Structs.ContainsKey("Weather") && game.Layout.Structs.ContainsKey("MapHeader")
            && WeatherFunctions.All(functions.Exists);
        if (_hasWeather)
        {
            _weatherColors = weather + (uint)game.Layout.Struct("Weather")["colorMapIndex"].Offset;
            _currentMapType = mapHeader + (uint)game.Layout.Struct("MapHeader")["mapType"].Offset;
        }

        var tables = game.Ids.Tables;
        var graphics = tables["objectEventGraphics"];
        _brendan = [.. CharacterGraphics.Select(name => graphics["OBJ_EVENT_GFX_BRENDAN_" + name])];
        _may = [.. CharacterGraphics.Select(name => graphics["OBJ_EVENT_GFX_MAY_" + name])];
        _tallGrass = tables["metatileBehaviors"]["MB_TALL_GRASS"];
        _longGrass = tables["metatileBehaviors"]["MB_LONG_GRASS"];
        _underground = (uint)tables["mapTypes"]["MAP_TYPE_UNDERGROUND"];
        _vanillaShadowsTag = tables.TryGetValue("configExtraTags", out var tags) ? (uint)tags["CONFIG_OW_OBJECT_VANILLA_SHADOWS"] : null;
        _dynamicPalette = (int)game.Layout.Constant("OBJ_EVENT_PAL_TAG_DYNAMIC");
        _characterSurfPalette = tables["objectEventPaletteTags"].TryGetValue("OBJ_EVENT_PAL_TAG_CHARACTER_SURF_BLOB", out int palette) ? palette : -1;
        foreach (var (name, action) in tables["movementActions"])
        {
            // sStepTimes, event_object_movement.c: how many frames a step of each speed takes
            int? frames = name.Contains("JUMP_2_", StringComparison.Ordinal) ? 32
                : name.Contains("WALK_SLOW", StringComparison.Ordinal) ? 32
                : name.Contains("WALK_NORMAL", StringComparison.Ordinal) ? 16
                : name.Contains("WALK_FASTEST", StringComparison.Ordinal) ? 2
                : name.Contains("WALK_FASTER", StringComparison.Ordinal) ? 4
                : name.Contains("WALK_FAST", StringComparison.Ordinal) || name.Contains("PLAYER_RUN", StringComparison.Ordinal)
                    || name.Contains("RIDE_WATER_CURRENT", StringComparison.Ordinal) ? 8
                : null;
            if (frames is { } count)
            {
                _stepFrames[action] = count;
            }

            if (name.Contains("JUMP_2_", StringComparison.Ordinal))
            {
                _jumps.Add(action);
            }
        }
    }

    /// <summary>A change the server sent, in the order it sent them.</summary>
    public void Update(int kind, int number, Spot spot, byte[]? appearance)
    {
        switch (kind)
        {
            case 1 or 2:
                var look = Appearance.Read(appearance);
                if (_people.TryGetValue(number, out var known))
                {
                    known.MoveTo(this, spot, look);
                }
                else if (_leaving.Remove(number, out var left))
                {
                    // Out of one place and into the next in the same round: across a map's edge, or to another channel
                    _people[number] = left.Person;
                    left.Person.MoveTo(this, spot, look);
                }
                else
                {
                    _people[number] = new Person(number, spot, look);
                }

                break;

            case 3:
                if (_people.Remove(number, out var leaving))
                {
                    _leaving[number] = (leaving, LeftForFrames);
                }

                break;

            case 4:
                foreach (var (id, person) in _people)
                {
                    _leaving[id] = (person, LeftForFrames);
                }

                _people.Clear();
                break;
        }
    }

    /// <summary>One picture's sprites, in front first, for the camera on <paramref name="map"/> at (<paramref name="cameraX"/>, <paramref name="cameraY"/>).</summary>
    public List<Shown> Draw(uint map, int cameraX, int cameraY, TimeTint tint, bool noShadows, bool followers)
    {
        _frame++;
        bool natural = NaturalLight(map);
        _tint = natural || (_hasWeather && tint.WeatherColors != 0) ? tint : null;
        _mapType = natural ? _mapTypes[map] : (byte)0;
        // The server's weather, which this PC's game doesn't run: its no-shadow bit leaves the shadows out
        _noShadows = noShadows;
        // As the game reads it: ADMG_CONFIG_EXTRA is ADMG_GetConfig
        _vanillaShadows = _vanillaShadowsTag is { } tag && _functions.Call(_context, "ADMG_GetConfig", tag).Value != 0;
        foreach (var (id, (person, frames)) in _leaving)
        {
            if (frames <= 1)
            {
                _leaving.Remove(id);
            }
            else
            {
                _leaving[id] = (person, frames - 1);
            }
        }

        var shown = new List<Piece>();
        foreach (var person in _people.Values)
        {
            person.Advance(this);
            if (Corner(map, person.Map) is not { } corner)
            {
                continue;
            }

            try
            {
                Draw(person, corner, cameraX, cameraY, followers, shown);
            }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException or InvalidDataException or IndexOutOfRangeException)
            {
                // One person the game can't draw from what was sent is left out; the others are still drawn
                if (_failed++ < 5)
                {
                    Console.Error.WriteLine($"remote-screen: another player could not be drawn: {error.Message}");
                }
            }
        }

        // The renderer puts the first of overlapping added sprites in front, so they go in the game's own order: priority first
        // (SortSprites), then the surf Pokémon and a mod's mount under the person at any height, then lower on the screen in
        // front; what was added first stays in front of the same row
        return [.. shown.OrderBy(piece => piece.Sprite.Priority).ThenBy(piece => piece.Behind ? 1 : 0)
            .ThenByDescending(piece => piece.Sprite.Bottom)
            .Select(piece => piece.Sprite with { Palette = Tinted(piece.Sprite.Palette) })];
    }

    private int _failed;

    // A person, their surf Pokémon or the mount a mod gives them, the sprites their mods put around them, and their follower,
    // with the top left corner of their map's tile (0, 0) at (cornerX, cornerY)
    private void Draw(Person person, (int X, int Y) corner, int cameraX, int cameraY, bool followers, List<Piece> shown)
    {
        int x = cameraX + (corner.X * 16), y = cameraY + (corner.Y * 16);
        bool mapShadows = MapShadows(person.Map);
        if (!person.Look.IsInvisible)
        {
            int bob = person.Travel switch { Surfing => Bob(), Diving => DiveBob(), _ => 0 };
            var origin = new Origin(x, y, bob);
            var palette = Add(shown, person.Body, person.Look.Graphics, person.Look.Behavior, origin, person.Look.Custom, mapShadows);
            if (person.Travel == Surfing)
            {
                // A mod that makes this character a mount takes the place of the game's surf Pokémon; the game's own has
                // Brendan's and May's colours, or a created character's
                var mount = person.Look.Custom is { } rider ? Mount(rider, person.Body, origin, SurfAnimation(person.Facing)) : null;
                if (mount is { } made)
                {
                    shown.Add(new Piece(made, true));
                }
                else if (palette is not null
                    && Effect(person.Look.Custom is null ? _surfBlob : _characterSurfBlob,
                        person.Look.Custom is null ? palette : Palette(_characterSurfPalette, -1, null, 0),
                        person.Body, origin, SurfAnimation(person.Facing), atTileCentre: true) is { } blob)
                {
                    shown.Add(new Piece(blob, true));
                }
            }

            if (person.Look.Custom is { } custom)
            {
                Sprites(custom, person, origin, shown);
            }
        }

        if (followers && person.Look.HasFollower)
        {
            Add(shown, person.Follower, person.Look.FollowerGraphics, person.Look.FollowerBehavior, new Origin(x, y, 0), null, mapShadows);
        }
    }

    private TimeTint? _tint;
    private uint _tintScratch;
    private readonly Dictionary<(ushort[] Palette, TimeTint Tint, byte MapType), ushort[]> _tinted = new(new TintComparer());
    private readonly Dictionary<uint, bool> _naturalLight = [];
    private readonly Dictionary<uint, byte> _mapTypes = [];

    // The type of the picture's map, or MAP_TYPE_NONE when it has no natural light
    private byte _mapType;

    // UpdatePalettesWithTime only tints on maps with natural light, by the game's own rule
    private bool NaturalLight(uint map)
    {
        if (!_naturalLight.TryGetValue(map, out bool natural))
        {
            natural = _game.Maps.TryGet(new MapId(map), out var info)
                && _functions.Call(_context, "MapHasNaturalLight", (uint)info.MapType).Value != 0;
            _naturalLight[map] = natural;
            _mapTypes[map] = natural && info is not null ? (byte)info.MapType : (byte)0;
        }

        return natural;
    }

    // A palette in the picture's weather, or as the game's TimeMixPalettes tints it for the time of day, worked out once for each tint
    private ushort[] Tinted(ushort[] palette)
    {
        if (_tint is not { } tint)
        {
            return palette;
        }

        if (_tinted.TryGetValue((palette, tint, _mapType), out var tinted))
        {
            return tinted;
        }

        if (_hasWeather && tint.WeatherColors != 0 && InWeather(palette, tint) is { } inWeather)
        {
            return Remember(palette, tint, inWeather);
        }

        // The time of day changes nothing on a map without natural light
        if (_mapType == 0)
        {
            return palette;
        }

        if (_tintScratch == 0 && (_tintScratch = _functions.Call(_context, "Alloc_", 72u, 0u).Value) == 0)
        {
            return palette;
        }

        uint source = _tintScratch, destination = _tintScratch + 32, blends = _tintScratch + 64;
        byte[] colours = new byte[32];
        Buffer.BlockCopy(palette, 0, colours, 0, 32);
        _context.WriteBytes(source, colours);
        _context.WriteBytes(blends, [.. BitConverter.GetBytes(tint.Blend0), .. BitConverter.GetBytes(tint.Blend1)]);
        _functions.Call(_context, "TimeMixPalettes", 1u, source, destination, blends, blends + 4, (uint)tint.Weight);
        _context.ReadBytes(destination, colours);
        tinted = new ushort[16];
        Buffer.BlockCopy(colours, 0, tinted, 0, 32);
        for (int i = 0; i < 16; i++)
        {
            tinted[i] &= 0x7FFF;
        }

        return Remember(palette, tint, tinted);
    }

    private ushort[] Remember(ushort[] palette, TimeTint tint, ushort[] tinted)
    {
        if (_tinted.Count > 4096)
        {
            _tinted.Clear();
        }

        _tinted[(palette, tint, _mapType)] = tinted;
        return tinted;
    }

    // Rain, lightning and drought, by the game's own ApplyWeatherColorMapToPals, which puts the time of day in where the game does.
    // This PC's game has no weather of its own, so the server's is written where the game reads it. Null when no sprite palette is free
    private ushort[]? InWeather(ushort[] palette, TimeTint tint)
    {
        if ((_weatherSlot ??= WeatherSlot()) is not { } slot)
        {
            return null;
        }

        uint offset = (256 + (slot * 16)) * 2;
        byte[] colours = new byte[32];
        Buffer.BlockCopy(palette, 0, colours, 0, 32);
        _context.WriteBytes(_palettesUnfaded + offset, colours);
        _context.WriteBytes(_timeBlend, [.. BitConverter.GetBytes(tint.Blend0), .. BitConverter.GetBytes(tint.Blend1),
            .. BitConverter.GetBytes((ushort)tint.Weight), .. BitConverter.GetBytes(tint.Daylight)]);
        _context.WriteBytes(_weatherColors, [(byte)tint.WeatherColors]);
        _context.WriteBytes(_currentMapType, [_mapType]);
        _functions.Call(_context, "ApplyWeatherColorMapToPals", 16 + slot, 1u);
        _context.ReadBytes(_palettesFaded + offset, colours);
        ushort[] shown = new ushort[16];
        Buffer.BlockCopy(colours, 0, shown, 0, 32);
        for (int i = 0; i < 16; i++)
        {
            shown[i] &= 0x7FFF;
        }

        return shown;
    }

    private uint? _weatherSlot;

    // A sprite palette kept for this. The game gives the first one other colours in the weather than the rest, so it takes the second
    private uint? WeatherSlot()
    {
        ResetPalettes();
        uint first = _functions.Call(_context, "AllocSpritePalette", WeatherTag).Value & 0xFF;
        uint slot = first == 0 ? _functions.Call(_context, "AllocSpritePalette", WeatherTag + 1).Value & 0xFF : first;
        if (first == 0)
        {
            _functions.Call(_context, "FreeSpritePaletteByTag", WeatherTag);
        }

        if (slot >= 16)
        {
            return null;
        }

        // Which palettes the weather changes, as the game sets it when a field starts
        _functions.Call(_context, "ResetPreservedPalettesInWeather");
        return slot;
    }

    private sealed class TintComparer : IEqualityComparer<(ushort[] Palette, TimeTint Tint, byte MapType)>
    {
        public bool Equals((ushort[] Palette, TimeTint Tint, byte MapType) x, (ushort[] Palette, TimeTint Tint, byte MapType) y) =>
            ReferenceEquals(x.Palette, y.Palette) && x.Tint == y.Tint && x.MapType == y.MapType;

        public int GetHashCode((ushort[] Palette, TimeTint Tint, byte MapType) obj) =>
            HashCode.Combine(System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(obj.Palette), obj.Tint, obj.MapType);
    }

    // The surf Pokémon and its rider rise and fall by a pixel every 4 frames, turning every 16 (UpdateBobbingEffect)
    private int Bob() => (int)(_frame & 31) < 16 ? -(int)((_frame & 15) >> 2) : -4 + (int)((_frame & 15) >> 2);

    // The diver sinks by a pixel every 4 frames and turns every 16, like the game's SpriteCB_UnderwaterSurfBlob (field_effect_helpers.c)
    private int DiveBob() { int f = (int)(_frame & 31); return f < 16 ? (f >> 2) + 1 : 3 - ((f & 15) >> 2); }

    private static int SurfAnimation(int facing) => facing switch { 2 => 1, 3 => 2, 4 => 3, _ => 0 };

    // The tile (0, 0) of a person's map, in the camera map's tiles: the same map, or one joined to it at an edge
    private (int X, int Y)? Corner(uint cameraMap, uint map)
    {
        if (map == cameraMap)
        {
            return (0, 0);
        }

        if (Shape(cameraMap) is not { } shape || Shape(map) is not { } other)
        {
            return null;
        }

        // FillSouthConnection and the others, fieldmap.c
        return shape.Connections.Where(c => c.Map == map).Select(c => c.Direction switch
        {
            1 => ((int, int)?)(c.Offset, shape.Height),
            2 => (c.Offset, -other.Height),
            3 => (-other.Width, c.Offset),
            4 => (shape.Width, c.Offset),
            _ => null,
        }).FirstOrDefault();
    }

    private MapShape? Shape(uint map)
    {
        if (_maps.TryGetValue(map, out var cached))
        {
            return cached;
        }

        MapShape? shape = null;
        if (_game.Maps.TryGet(new MapId(map), out var info))
        {
            var connections = new List<(int, int, uint)>();
            if (new MapHeaderView(info.HeaderAddress).Connections is not 0 and var list)
            {
                var view = new MapConnectionsView(list);
                for (int i = 0; i < view.Count; i++)
                {
                    var connection = MapConnectionView.ElementAt(view.Connections, i);
                    connections.Add((connection.Direction, connection.Offset, connection.MapId));
                }
            }

            shape = new MapShape(info.Width, info.Height, connections);
        }

        return _maps[map] = shape;
    }

    // A person or follower, and the tall grass over them; returns their colours, or null if they couldn't be drawn
    private ushort[]? Add(List<Piece> shown, Walker walker, int graphicsId, int behavior, Origin origin, Created? custom, bool mapShadows)
    {
        var (info, wide) = Info(graphicsId, custom);
        if (info == 0)
        {
            return null;
        }

        var graphics = new ObjectEventGraphicsInfoView(info);
        if (wide is null && (!IsSpriteSize(graphics.Width) || !IsSpriteSize(graphics.Height)))
        {
            return null;
        }

        var (image, flip) = walker.Frame(graphics.Anims);
        int width, height;
        byte[]? tiles;
        if (wide is not null && image >= 0 && image < wide.Frames.Length)
        {
            // A mod painted wider walking frames for this character (such as wings), using the same frame index as the 16-wide walk
            (width, height, tiles) = (wide.Width, wide.Height, wide.Frames[image]);
        }
        else
        {
            (width, height) = (graphics.Width, graphics.Height);
            if (!IsSpriteSize(width) || !IsSpriteSize(height))
            {
                return null;
            }

            tiles = Tiles(graphics, image, width * height / 2);
        }

        var palette = Palette(graphics.PaletteTag, graphicsId, custom, info);
        if (tiles is null || palette is null)
        {
            return null;
        }

        int footX = origin.CornerX + (walker.X * 16) + walker.OffsetX, footY = origin.CornerY + (walker.Y * 16) + walker.OffsetY;
        int priority = ElevationPriority[walker.Elevation & 0xF];
        // Tall grass covers the feet of whoever stands in it, in front of them
        if (walker.OffsetX == 0 && walker.OffsetY == 0 && (behavior == _tallGrass || behavior == _longGrass))
        {
            if (Effect(behavior == _tallGrass ? _tallGrassTemplate : _longGrassTemplate, PaletteData(Peek<uint>(_fieldEffectPalette1)), walker, origin with { Bob = 0 }, 0, atTileCentre: false) is { } grass)
            {
                shown.Add(new Piece(grass, false));
            }
        }

        shown.Add(new Piece(new Shown(footX + 8 - (width / 2), footY + 16 - height + walker.Lift + origin.Bob, width, height, priority, flip, footY + 16, tiles, palette), false));
        Shadow(shown, walker, graphics, behavior, origin, mapShadows);
        return palette;
    }

    // The shadow the game puts under a person or their follower, from SetUpShadow and UpdateShadowFieldEffect: the template for
    // the graphics' shadow size, at the person's priority and behind them, drawn semi-transparent so the picture's own
    // BLDCNT/BLDALPHA blend it with the ground. Left out on maps without shadows, for graphics with no shadow, on ground that
    // hides shadows, when vanilla shadows are on outside a jump, and while the server's weather turns shadows off with its
    // no-shadow bit
    private void Shadow(List<Piece> shown, Walker walker, ObjectEventGraphicsInfoView graphics, int behavior, Origin origin, bool mapShadows)
    {
        int size = graphics.ShadowSize;
        if (_noShadows
            || !mapShadows
            || (_vanillaShadows && !walker.IsJumping)
            || size >= ShadowNone
            || size >= _shadowTemplates.Length
            || _shadowTemplates[size] == 0
            || _shadowOffsets == 0
            || _fogPalette == 0
            || NoShadowGround(behavior))
        {
            return;
        }

        if (Effect(_shadowTemplates[size], PaletteData(_fogPalette), walker, origin with { Bob = 0 }, 0, atTileCentre: false) is not { } picture)
        {
            return;
        }

        // The effect stands on the walker's feet row and adds one to its row; the shadow hangs above the feet by its own
        // vertical offset and half its height (gShadowVerticalOffsets), and the surf Pokémon's bob doesn't lift it
        int feetY = picture.Bottom - 1;
        shown.Add(new Piece(picture with
        {
            Y = feetY - Peek<ushort>(_shadowOffsets + ((uint)size * 2)) - (picture.Height / 2),
            Bottom = feetY,
            SemiTransparent = true,
        }, true));
    }

    // On tall grass, in puddles, over surfable water, in hot springs and on deep sand the game stops an object's shadow. For
    // hot springs, deep sand and leaving water the game tests the current and previous metatile; this tests the current one,
    // which is what the server sends
    private bool NoShadowGround(int behavior)
    {
        if (!_noShadowGround.TryGetValue(behavior, out bool noShadow))
        {
            noShadow = _functions.Call(_context, "MetatileBehavior_IsPokeGrass", (uint)behavior).Value != 0
                || _functions.Call(_context, "MetatileBehavior_IsPuddle", (uint)behavior).Value != 0
                || _functions.Call(_context, "MetatileBehavior_IsSurfableWaterOrUnderwater", (uint)behavior).Value != 0
                || _functions.Call(_context, "MetatileBehavior_IsHotSprings", (uint)behavior).Value != 0
                || _functions.Call(_context, "MetatileBehavior_IsDeepSand", (uint)behavior).Value != 0;
            _noShadowGround[behavior] = noShadow;
        }

        return noShadow;
    }

    // Which maps draw shadows under the game's people (CurrentMapHasShadows): every map but the underground
    private bool MapShadows(uint map)
    {
        if (!_mapsHaveShadows.TryGetValue(map, out bool shadows))
        {
            shadows = _game.Maps.TryGet(new MapId(map), out var info) && info.MapType != _underground;
            _mapsHaveShadows[map] = shadows;
        }

        return shadows;
    }

    // A field effect's picture over a walker's tile: the first frame of animation `animation`, or null if it can't be drawn.
    // The surf Pokémon has its middle on the tile's middle, as FldEff_SurfBlob places it (SetSpritePosToOffsetMapCoords with
    // 8, 8), whatever its size; tall grass stands on the tile's bottom row so it covers the feet
    private Shown? Effect(uint template, ushort[]? colours, Walker walker, Origin origin, int animation, bool atTileCentre)
    {
        uint images = Peek<uint>(template + TemplateImages), anims = Peek<uint>(template + TemplateAnims);
        var oamData = new OamDataView(Peek<uint>(template + TemplateOam));
        int size = (oamData.Shape * 4) + oamData.Size;
        if (size >= Widths.Length)
        {
            return null;
        }

        int width = Widths[size], height = Heights[size];
        if (images == 0 || anims == 0)
        {
            return null;
        }

        uint command = Peek<uint>(Peek<uint>(anims + ((uint)animation * 4)));
        int image = (int)(command & 0xFFFF);
        bool flip = ((command >> 22) & 1) != 0;
        var first = new SpriteFrameImageView(images);
        uint data = first.RelativeFrames ? first.Data + (uint)(first.Size * image) : new SpriteFrameImageView(images + ((uint)image * (uint)SpriteFrameImageView.StructSize)).Data;
        var tiles = Read(data, width * height / 2);
        if (colours is null)
        {
            return null;
        }

        int footX = origin.CornerX + (walker.X * 16) + walker.OffsetX, footY = origin.CornerY + (walker.Y * 16) + walker.OffsetY;
        int top = atTileCentre ? footY + 8 - (height / 2) : footY + 16 - height;
        return new Shown(footX + 8 - (width / 2), top + origin.Bob, width, height, ElevationPriority[walker.Elevation & 0xF],
            flip, footY + 16 + (atTileCentre ? 0 : 1), tiles, colours);
    }

    // A mod's mount for a created character, in place of the game's surf Pokémon: the mods are asked in the order their inputs
    // came in the appearance, and the first that makes a picture for this character is drawn; null if none does
    private Shown? Mount(Created custom, Walker walker, Origin origin, int animation)
    {
        foreach (var (modId, bytes) in custom.Inputs)
        {
            if (RemoteScreenMod.SurfMountOf(modId) is not { } mount)
            {
                continue;
            }

            (byte[] Tiles, ushort[] Palette, int Width, int Height)? picture;
            try
            {
                picture = mount(_context, bytes, animation);
            }
            catch (Exception error)
            {
                // One mod that can't make its mount leaves the game's surf Pokémon under the character
                WarnOnce(modId, $"The {modId} mod could not make the mount another player rides: {error.Message}");
                continue;
            }

            if (picture is not { } made)
            {
                continue;
            }

            if (!IsSpriteSize(made.Width) || !IsSpriteSize(made.Height) || made.Tiles.Length != made.Width * made.Height / 2
                || made.Palette.Length != 16)
            {
                WarnOnce(modId, $"The {modId} mod makes a mount that can't be drawn: {made.Width}x{made.Height}, {made.Tiles.Length} bytes of tiles, {made.Palette.Length} colours.");
                continue;
            }

            return Placed(made.Tiles, made.Palette, made.Width, made.Height, walker, origin);
        }

        return null;
    }

    // A mod's picture under a surfing character, placed as the game places its own surf Pokémon: the picture's middle on the
    // tile's middle, with the walker's priority, and behind them
    private static Shown Placed(byte[] tiles, ushort[] palette, int width, int height, Walker walker, Origin origin)
    {
        int footX = origin.CornerX + (walker.X * 16) + walker.OffsetX, footY = origin.CornerY + (walker.Y * 16) + walker.OffsetY;
        return new Shown(footX + 8 - (width / 2), footY + 8 - (height / 2) + origin.Bob, width, height,
            ElevationPriority[walker.Elevation & 0xF], false, footY + 16, tiles, palette);
    }

    // Sprites a mod puts around a person, such as a trail behind them: it's told the person's number, its inputs for them, where
    // their feet are in the map's pixels, which way they face and whether they are walking in this picture, and places each of
    // its sprites by how far it is from those feet
    private void Sprites(Created custom, Person person, Origin origin, List<Piece> shown)
    {
        int footX = origin.CornerX + (person.Body.X * 16) + person.Body.OffsetX + 8;
        int footY = origin.CornerY + (person.Body.Y * 16) + person.Body.OffsetY + 16;
        bool walking = person.Body.OffsetX != 0 || person.Body.OffsetY != 0;
        foreach (var (modId, bytes) in custom.Inputs)
        {
            if (RemoteScreenMod.PersonSpritesOf(modId) is not { } sprites)
            {
                continue;
            }

            IReadOnlyList<(int Dx, int Dy, int Width, int Height, int Priority, byte[] Tiles, ushort[] Palette)> made;
            try
            {
                made = sprites(_context, person.Number, bytes, (footX, footY, person.Facing, walking));
            }
            catch (Exception error)
            {
                WarnOnce(modId, $"The {modId} mod could not say what to draw around another player: {error.Message}");
                continue;
            }

            if (made is not { } list)
            {
                continue;
            }

            foreach (var sprite in list)
            {
                if (!IsSpriteSize(sprite.Width) || !IsSpriteSize(sprite.Height) || sprite.Priority is < 0 or > 3
                    || sprite.Tiles.Length != sprite.Width * sprite.Height / 2 || sprite.Palette.Length != 16)
                {
                    WarnOnce(modId, $"The {modId} mod adds a sprite that can't be drawn: {sprite.Width}x{sprite.Height}, priority {sprite.Priority}.");
                    break;
                }

                // The game sorts sprites (BuildOamBuffer) by their OAM priority, then by their subpriority, which for a person
                // standing on the map is smaller the lower on the screen they are, then by their top row, and only then by the
                // order they were made in. The person is added before this, so one of their sprites that ties with them on
                // priority and row sorts behind them
                shown.Add(new Piece(new Shown(footX + sprite.Dx, footY + sprite.Dy, sprite.Width, sprite.Height, sprite.Priority, false,
                    footY + sprite.Dy + sprite.Height, sprite.Tiles, sprite.Palette), false));
            }
        }
    }

    private readonly HashSet<string> _warned = new(StringComparer.Ordinal);

    // What a mod couldn't do, said once: it is asked again every picture
    private void WarnOnce(string modId, string message)
    {
        if (_warned.Add(modId))
        {
            RemoteScreenMod.Log?.Warn(message);
        }
    }

    // A GBA sprite's width and height, by its shape and size
    private static readonly int[] Widths = [8, 16, 32, 64, 16, 32, 32, 64, 8, 8, 16, 32];
    private static readonly int[] Heights = [8, 16, 32, 64, 8, 8, 16, 32, 16, 32, 32, 64];

    private int StepFrames(int action, int travel) =>
        _stepFrames.TryGetValue(action, out int frames) ? frames : travel switch { 1 or 3 or 4 => 8, 2 => 4, _ => 16 };

    private sealed record MapShape(int Width, int Height, List<(int Direction, int Offset, uint Map)> Connections);
}
