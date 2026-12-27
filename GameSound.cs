using ADMG101.ModApi.Rendering;
using EmeraldExpansion.Sdk;

namespace EmeraldExpansion.Mods.RemoteScreen;

/// <summary>The memory of Emerald Expansion's sound engine (m4a): its music players and their tracks, the notes they play, and Pokémon cries.</summary>
internal sealed class GameSound : IGameSound
{
    // struct SoundInfo, m4a_internal.h: its settings, then its channels between pointers to code and the mixed sound
    private const uint SettingsStart = 5, Mode = 9, SettingsEnd = 28, UsualChannelsStart = 80, ToneSize = 64;
    private const int ModeMono = 1;

    // struct MusicPlayerInfo and struct MusicPlayer, m4a_internal.h: what never changes is left out
    private const uint PlayerMemory = 24, PlayerTempo = 28, PlayerTracks = 44, PlayerTone = 48, PlayerCode = 56, PlayerSize = 64;
    private const uint Players = 4, Cries = 2, TableStride = 12, TableTracks = 4, TableTrackCount = 8;
    private const int TrackSize = 80, CrySize = 52, MemorySize = 16;

    // struct CgbChannel, m4a_internal.h: a note on one of the sound hardware's own channels
    private const uint Tones = 4, WaveTone = 3, ToneWave = 40;
    private const byte ToneOn = 0xC7, ToneStop = 0x40, ToneStart = 0x80;

    // How many channels the engine uses and how it mixes them, in SoundInfo, and how deep a track's patterns go
    private const uint MaxChannelsAt = 6, DmaPeriodAt = 11, SamplesAt = 16;
    private const int MaxPatternLevel = 3;

    // MAX_DIRECTSOUND_CHANNELS, in a build whose layout doesn't say
    private const uint UsualChannels = 12;

    // A track's command that starts a Game Boy song, in an engine that plays those, and which channels a sound effect has taken from one
    private const string GameBoySongs = "ply_gbs_switch", GameBoyEffects = "gGBSSFXActiveMask";

    // Pointers the engine reads: in a channel (SoundChannel and CgbChannel), a track (MusicPlayerTrack), a player and a cry's song
    private static readonly uint[] ChannelReads = [36, 40], TrackReads = [40, 64, 68, 72, 76], GameBoyTrackReads = [36, 64, 68],
        PlayerReads = [0, 48], SongReads = [4, 8, 12, 20];

    // ... and pointers it writes through, with the size of what they point to
    private static readonly uint[] ChannelWrites = [44, 48, 52];
    private const uint TrackChannel = 32, TrackPatternLevel = 2, PlayerTrackCount = 8;

    private readonly uint _tones;
    private readonly Lazy<Layout> _layout;
    private readonly ExpansionGame _game;
    private readonly uint _info, _channels, _channelsStart, _channelSize;
    private readonly bool _hasGameBoySongs;
    private Func<bool>? _before;
    private Action? _after;
    private bool _isAnothers, _isResuming;
    private int _heardAs = -1;

    public GameSound(ExpansionGame game)
    {
        _game = game;
        _info = game.Symbols.Address("gSoundInfo");
        _tones = game.Symbols.Address("gCgbChans");
        _hasGameBoySongs = game.Functions.Exists(GameBoySongs);
        (_channels, _channelsStart, _channelSize) = (UsualChannels, UsualChannelsStart, ToneSize);
        if (game.Layout.Structs.TryGetValue("SoundInfo", out var info) && game.Layout.Structs.TryGetValue("SoundChannel", out var channel))
        {
            var channels = info.Fields.First(field => field.Name == "chans");
            (_channelsStart, _channelSize) = ((uint)channels.Offset, (uint)channel.Size);
            _channels = (uint)channels.Size / _channelSize;
        }

        _layout = new Lazy<Layout>(() => Find(game));
        game.Functions.Wrap("m4aSoundMain", (context, next) =>
        {
            if (_before?.Invoke() == false)
            {
                return;
            }

            ChooseOutput(context);
            if (_isResuming)
            {
                _isResuming = false;
                ResumeTones(context);
            }
            next();
            _after?.Invoke();
        });
    }

    /// <inheritdoc/>
    public IReadOnlyList<(uint Address, int Length)> State => _layout.Value.State;

    /// <inheritdoc/>
    public void Watch(Func<bool> before, Action after) => (_before, _after) = (before, after);

    /// <inheritdoc/>
    public void Resume() => (_isAnothers, _isResuming, _heardAs) = (true, true, -1);

    /// <inheritdoc/>
    public bool Accepts(ReadOnlySpan<byte> state)
    {
        var view = new StateView(State, state);
        uint info = _info, channels = info + _channelsStart;
        // Both games run the same ROM and so mix alike, and this PC's place in its own mixed sound only fits its own sizes
        if (view.Byte(info + MaxChannelsAt) > _channels || view.Byte(info + DmaPeriodAt) != Guest.Memory.Peek<byte>(info + DmaPeriodAt)
            || view.Word(info + SamplesAt) != Guest.Memory.Peek<uint>(info + SamplesAt))
        {
            return false;
        }

        // A track's chain holds the engine's channels and the hardware's, which can differ in size
        uint linked = Math.Min(_channelSize, ToneSize);
        for (uint channel = channels; channel < channels + (_channels * _channelSize); channel += _channelSize)
        {
            if (!view.Points(channel, ChannelReads, ChannelWrites, linked))
            {
                return false;
            }
        }

        for (uint tone = _tones; tone < _tones + (Tones * ToneSize); tone += ToneSize)
        {
            if (!view.Points(tone, ChannelReads, ChannelWrites, linked))
            {
                return false;
            }
        }

        foreach (var (player, tracks, count) in _layout.Value.Players)
        {
            if (view.Byte(player + PlayerTrackCount) > count || !view.Points(player, PlayerReads, [], 0))
            {
                return false;
            }

            for (uint track = tracks; track < tracks + (count * (uint)TrackSize); track += (uint)TrackSize)
            {
                // A Game Boy song names its channel in the high half, from 1, and keeps its pointers elsewhere in the track (struct GBSTrack)
                byte level = view.Byte(track + TrackPatternLevel);
                bool isGameBoySong = _hasGameBoySongs && level > 0xF;
                if ((isGameBoySong ? level & 0xF : level) > MaxPatternLevel || (isGameBoySong && level >> 4 > Tones)
                    || !view.Points(track, isGameBoySong ? GameBoyTrackReads : TrackReads, [TrackChannel], linked))
                {
                    return false;
                }
            }
        }

        foreach (uint song in _layout.Value.Songs)
        {
            if (!view.Points(song, SongReads, [], 0))
            {
                return false;
            }
        }

        return true;
    }

    // Notes the hardware plays start again, as in the other game, unless they're ending; the hardware's other channels go quiet
    private void ResumeTones(GuestContext context)
    {
        for (uint number = 1, tone = _tones; number <= Tones; number++, tone += ToneSize)
        {
            byte flags = Guest.Memory.Peek<byte>(tone);
            if ((flags & ToneOn) == 0)
            {
                _game.Functions.Call(context, "CgbOscOff", number);
            }
            else if ((flags & ToneStop) == 0)
            {
                Guest.Memory.Poke<byte>(tone) = ToneStart;
            }
        }

        // The hardware here doesn't hold the wave the other game's does, so the next note on the channel loads it, even if none plays now
        Guest.Memory.Poke<uint>(_tones + ((WaveTone - 1) * ToneSize) + ToneWave) = 0;
    }

    // Stereo or mono is the other game's option, which that game also told its sound hardware
    private void ChooseOutput(GuestContext context)
    {
        if (_isAnothers && (Guest.Memory.Peek<byte>(_info + Mode) & ModeMono) is var mono && mono != _heardAs)
        {
            _heardAs = mono;
            _game.Functions.Call(context, "SetPokemonCryStereo", mono == 0 ? 1u : 0u);
            if (_hasGameBoySongs)
            {
                SetStereoOption(mono == 0);
            }
        }
    }

    // A Game Boy song reads the player's option itself. This PC's game was taken over before it loaded a save, so this one isn't the
    // player's: loading theirs replaces it.
    private void SetStereoOption(bool isStereo)
    {
        uint save = Guest.Memory.Peek<uint>(_game.Symbols.Address("gSaveBlock2Ptr"));
        var option = _game.Layout.Struct("SaveBlock2").Fields.First(field => field.Name == "optionsSound");
        ref byte options = ref Guest.Memory.Poke<byte>(save + (uint)option.Offset);
        byte bit = (byte)(1 << option.BitShift);
        options = (byte)(isStereo ? options | bit : options & ~bit);
    }

    private Layout Find(ExpansionGame game)
    {
        uint cries = game.Symbols.Address("gPokemonCryMusicPlayers"), table = game.Symbols.Address("gMPlayTable");
        uint cryTracks = game.Symbols.Address("gPokemonCryTracks"), song = game.Symbols.Address("gPokemonCrySong"), songs = game.Symbols.Address("gPokemonCrySongs");
        var state = new List<(uint, int)>
        {
            (_info + SettingsStart, (int)(SettingsEnd - SettingsStart)), (_info + _channelsStart, (int)(_channels * _channelSize)),
            (_tones, (int)(Tones * ToneSize)), (game.Symbols.Address("gMPlayMemAccArea"), MemorySize),
            (song, CrySize), (songs, CrySize * (int)Cries), (cryTracks, TrackSize * 2 * (int)Cries),
        };
        if (_hasGameBoySongs && game.Symbols.TryGetAddress(GameBoyEffects, out uint effects))
        {
            state.Add((effects, 1));
        }

        var players = new List<(uint, uint, uint)>();
        for (uint cry = 0; cry < Cries; cry++)
        {
            AddPlayer(state, cries + (cry * PlayerSize));
            players.Add((cries + (cry * PlayerSize), cryTracks + (cry * 2 * TrackSize), 2));
        }

        for (uint entry = table; entry < table + (Players * TableStride); entry += TableStride)
        {
            uint player = Guest.Memory.Peek<uint>(entry), tracks = Guest.Memory.Peek<uint>(entry + TableTracks), count = Guest.Memory.Peek<byte>(entry + TableTrackCount);
            AddPlayer(state, player);
            state.Add((tracks, TrackSize * (int)count));
            players.Add((player, tracks, count));
        }

        return new Layout(state, players, [song, songs, songs + CrySize]);
    }

    private static void AddPlayer(List<(uint, int)> state, uint player)
    {
        state.Add((player, (int)PlayerMemory));
        state.Add((player + PlayerTempo, (int)(PlayerTracks - PlayerTempo)));
        state.Add((player + PlayerTone, (int)(PlayerCode - PlayerTone)));
    }

    private sealed record Layout(IReadOnlyList<(uint, int)> State, List<(uint Player, uint Tracks, uint Count)> Players, uint[] Songs);

    // Another game's state, read as the engine would find it once it's in place
    private readonly ref struct StateView
    {
        private const uint RamStart = 0x02000000, RomStart = 0x08000000;
        private readonly IReadOnlyList<(uint Address, int Length)> _regions;
        private readonly ReadOnlySpan<byte> _bytes;

        public StateView(IReadOnlyList<(uint Address, int Length)> regions, ReadOnlySpan<byte> bytes)
        {
            _regions = regions;
            _bytes = bytes;
        }

        public byte Byte(uint address) => Offset(address, 1) is >= 0 and var at ? _bytes[at] : Guest.Memory.Peek<byte>(address);

        public uint Word(uint address) =>
            Offset(address, 4) is >= 0 and var at ? System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(_bytes[at..]) : Guest.Memory.Peek<uint>(address);

        // What the engine reads from may be anywhere it can read harmlessly; what it writes through must be whole within the state
        public bool Points(uint at, uint[] reads, uint[] writes, uint size)
        {
            foreach (uint field in reads)
            {
                uint to = Word(at + field);
                if (to >= RamStart && Offset(to, 1) < 0 && (to < RomStart || !Guest.Memory.TryGetSpan(to, 1, out _)))
                {
                    return false;
                }
            }

            foreach (uint field in writes)
            {
                uint to = Word(at + field);
                if (to != 0 && Offset(to, (int)size) < 0)
                {
                    return false;
                }
            }

            return true;
        }

        private int Offset(uint address, int size)
        {
            int start = 0;
            foreach (var (from, length) in _regions)
            {
                if (address >= from && address - from + (uint)size <= (uint)length)
                {
                    return start + (int)(address - from);
                }

                start += length;
            }

            return -1;
        }
    }
}
