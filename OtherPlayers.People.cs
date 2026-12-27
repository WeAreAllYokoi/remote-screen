namespace EmeraldExpansion.Mods.RemoteScreen;

internal sealed partial class OtherPlayers
{
    // sJumpY_High, event_object_movement.c: a jump over a ledge, two frames each
    private static readonly sbyte[] JumpHeights = [-4, -6, -8, -10, -11, -12, -12, -12, -11, -10, -9, -8, -6, -4, 0, 0];

    private readonly record struct Step(int Dx, int Dy, bool IsNear, int Frames, bool IsJump);

    /// <summary>A character the player put together: its look, and what every mod painting it needs besides.</summary>
    private readonly record struct Created(byte[] Look, (string ModId, byte[]? Bytes)[] Inputs);

    /// <summary>The appearance bytes the player-positions mod writes (its Appearance class says what each one is).</summary>
    private sealed class Appearance
    {
        public const int Size = 45;
        private const int Look = 7, Follower = 31, PlayerCommands = 41, FollowerCommands = 43;
        private static readonly byte[] Unknown = new byte[Size];
        private readonly byte[] _bytes;

        private Appearance(byte[] bytes)
        {
            _bytes = bytes;
            if ((bytes[4] & 2) == 0)
            {
                Custom = null;
                return;
            }

            var inputs = bytes[0] == 2 ? RemoteScreenMod.ReadInputs(bytes.AsSpan(Size)) : null;
            Custom = new Created(bytes[Look..Follower], inputs is { } read ? [.. read] : []);
        }

        public int Graphics => BitConverter.ToUInt16(_bytes, 1);

        public int Animation => _bytes[3];

        /// <summary>The command of the player's animation their sprite shows now (sprite.animCmdIndex).</summary>
        public int Command => _bytes[PlayerCommands];

        /// <summary>Whether the player's sprite holds that command instead of playing on (sprite.animPaused).</summary>
        public bool Paused => (_bytes[PlayerCommands + 1] & 1) != 0;

        public bool IsInvisible => (_bytes[4] & 1) != 0;

        /// <summary>A created character's look and its mods' inputs, or null for Brendan, May or anyone else the game has.</summary>
        public Created? Custom { get; }

        public bool HasFollower => (_bytes[4] & 4) != 0;

        public int Action => _bytes[5];

        public int Behavior => _bytes[6];

        public int FollowerGraphics => BitConverter.ToUInt16(_bytes, Follower);

        public int FollowerAnimation => _bytes[Follower + 2];

        /// <summary>The command of the follower's animation their sprite shows now.</summary>
        public int FollowerCommand => _bytes[FollowerCommands];

        /// <summary>Whether the follower's sprite holds that command instead of playing on.</summary>
        public bool FollowerPaused => (_bytes[FollowerCommands + 1] & 1) != 0;

        public short FollowerX => BitConverter.ToInt16(_bytes, Follower + 3);

        public short FollowerY => BitConverter.ToInt16(_bytes, Follower + 5);

        public int FollowerElevation => _bytes[Follower + 7];

        public int FollowerAction => _bytes[Follower + 8];

        public int FollowerBehavior => _bytes[Follower + 9];

        // Formats 1 and 2 are read; bytes of another format, or none, are read as nobody in particular
        public static Appearance Read(byte[]? bytes) =>
            new(bytes is { Length: >= Size } data && data[0] is 1 or 2 ? data : Unknown);
    }

    private sealed class Person(int number, Spot spot, Appearance look)
    {
        /// <summary>The number the server knows the person by, which is kept as they move from map to map.</summary>
        public int Number { get; } = number;

        public uint Map { get; private set; } = spot.Map;

        public int Facing { get; private set; } = spot.Facing;

        public int Travel { get; private set; } = spot.Travel;

        public Appearance Look { get; private set; } = look;

        public Walker Body { get; } = new(spot.X, spot.Y, spot.Elevation);

        public Walker Follower { get; } = new(look.FollowerX, look.FollowerY, look.FollowerElevation);

        public void MoveTo(OtherPlayers players, Spot spot, Appearance look)
        {
            // Across a map's edge, the walk goes on in the new map's tiles: the old map's corner is at (dx, dy) in them
            var (dx, dy) = spot.Map == Map ? (0, 0) : players.Corner(spot.Map, Map) ?? (0, 0);
            bool isNear = spot.Map == Map || players.Corner(spot.Map, Map) is not null;
            Facing = spot.Facing;
            Body.MoveTo(spot.X, spot.Y, spot.Elevation, new Step(dx, dy, isNear, players.StepFrames(look.Action, spot.Travel), players._jumps.Contains(look.Action)));
            Follower.MoveTo(look.FollowerX, look.FollowerY, (byte)look.FollowerElevation,
                new Step(dx, dy, isNear && Look.HasFollower, players.StepFrames(look.FollowerAction, spot.Travel), players._jumps.Contains(look.FollowerAction)));
            (Map, Travel, Look) = (spot.Map, spot.Travel, look);
        }

        public void Advance(OtherPlayers players)
        {
            Body.Advance(Look.Animation, Look.Command, Look.Paused);
            Follower.Advance(Look.FollowerAnimation, Look.FollowerCommand, Look.FollowerPaused);
        }
    }

    /// <summary>A person or a follower: the tile they stand on, how far they still have to walk to it, and their animation.</summary>
    private sealed class Walker(int x, int y, int elevation)
    {
        private readonly Animator _animator = new();
        private int _fromX, _fromY, _frames, _duration;
        private bool _isJump;

        public int X { get; private set; } = x;

        public int Y { get; private set; } = y;

        public int Elevation { get; private set; } = elevation;

        public int OffsetX => _duration == 0 ? 0 : _fromX * _frames / _duration;

        public int OffsetY => _duration == 0 ? 0 : _fromY * _frames / _duration;

        /// <summary>How high a jump lifts them now.</summary>
        public int Lift => _isJump && _duration > 0 ? JumpHeights[Math.Clamp((_duration - _frames) * JumpHeights.Length / _duration, 0, JumpHeights.Length - 1)] : 0;

        /// <summary>Whether they are in the air of a ledge jump now.</summary>
        public bool IsJumping => _isJump && _duration > 0;

        // A one-tile move is walked, a straight two-tile one over a ledge is jumped, and anything else (a warp) is placed
        public void MoveTo(int x, int y, int elevation, Step step)
        {
            int fromX = X + step.Dx - x, fromY = Y + step.Dy - y;
            int tiles = Math.Abs(fromX) + Math.Abs(fromY);
            bool walks = step.IsNear && (tiles == 1 || (tiles == 2 && (fromX == 0 || fromY == 0) && step.IsJump));
            if (tiles > 0)
            {
                (_fromX, _fromY) = walks ? ((OffsetX + (fromX * 16)), (OffsetY + (fromY * 16))) : (0, 0);
                (_duration, _frames, _isJump) = walks ? (Math.Max(1, step.Frames), Math.Max(1, step.Frames), tiles == 2) : (0, 0, false);
            }

            (X, Y, Elevation) = (x, y, elevation);
        }

        public void Advance(int animation, int command, bool paused)
        {
            if (_frames > 0)
            {
                _frames--;
            }

            _animator.Advance(animation, command, paused);
        }

        public (int Image, bool Flip) Frame(uint anims) => _animator.Frame(anims);
    }

    /// <summary>Where a walker is in their animation: the command it shows, and how many frames it still shows it.</summary>
    private sealed class Animator
    {
        private int _animation = -1, _command, _sent, _delay;

        // The game sends the animation and the command of it the sprite shows. The picture follows that command: held while
        // paused, and taken up again whenever it changes while playing, stepped through here (as the game's AnimateSprite does)
        // between updates
        public void Advance(int animation, int command, bool paused)
        {
            if (animation != _animation)
            {
                (_animation, _command, _sent, _delay) = (animation, command, command, -1);
            }
            else if (paused || command != _sent)
            {
                (_command, _sent, _delay) = (command, command, -1);
            }
            else if (_delay > 0)
            {
                _delay--;
            }
        }

        // The frame of the animation now, as the game's AnimateSprite steps through it
        public (int Image, bool Flip) Frame(uint anims)
        {
            if (anims == 0 || _animation < 0)
            {
                return (0, false);
            }

            uint commands = Peek<uint>(anims + ((uint)_animation * 4));
            for (int guard = 0; guard < 64; guard++)
            {
                uint command = Peek<uint>(commands + ((uint)_command * 4));
                short type = (short)(command & 0xFFFF);
                if (type == -2)
                {
                    _command = (int)((command >> 16) & 0x3F);
                    continue;
                }

                if (type is -1 or -3)
                {
                    // END keeps the last frame; LOOP is passed over
                    _command = Math.Max(0, _command - (type == -1 ? 1 : -1));
                    if (type == -1)
                    {
                        command = Peek<uint>(commands + ((uint)_command * 4));
                        return ((int)(command & 0xFFFF), ((command >> 22) & 1) != 0);
                    }

                    continue;
                }

                if (_delay < 0)
                {
                    _delay = Math.Max(0, (int)((command >> 16) & 0x3F) - 1);
                }
                else if (_delay == 0)
                {
                    _command++;
                    _delay = -1;
                    continue;
                }

                return ((int)(command & 0xFFFF), ((command >> 22) & 1) != 0);
            }

            return (0, false);
        }
    }
}
