# Remote Screen

Lets players see, hear and play Pokémon Emerald Expansion on an ADMG-101 game server.

A game server never sends pictures or sound. It tells each player's PC how to make them from the player's own ROM. The
server knows nothing of the game itself, so this mod tells it how Emerald Expansion draws and plays what it does. It
also draws the other players on each player's screen, with the Pokémon that follow them, and takes players past the
title screen straight into their game. It goes on the server, and every server for the game needs it: without it, a
server doesn't start for players.

## What it shows

This is a working example for romhackers: everything a game has to say about itself to be played on a server.

| The server asks for | Which means | In |
|---|---|---|
| `IGameTiles` | How the game draws what isn't in the ROM as it is, such as letters, windows and pictures it unpacks | `RemoteScreenMod.cs`, `Canvas.cs` |
| `IGameSound` | Where the game's sound engine keeps what it plays | `GameSound.cs` |
| `IGameStart` | Going straight into the game | `StraightIn.cs` |
| `IGamePeople` | Drawing the other players on a player's PC | `OtherPlayers.cs` |

`RemoteScreenMod.cs` is the place to start. It reads the game's own calls as the game makes them, so the game itself
plays the same. `RemoteScreenMod.Characters.cs` does the same for characters that players put together, and
`RemoteScreenMod.Battles.cs` for battles.

It's made for our numbered builds of Emerald Expansion, build 48 now. It also loads on a hack built from Emerald
Expansion if the hack's ROM [describes its own
build](https://github.com/ADMG-101/ADMG-101/tree/master/tools/describe-build) and the hack still has what the mod uses.

## Your own game

A server asks for each job by its service, not by this mod's name. A mod made for your own hack that provides one of
these services is used instead of this one, for that job. [What a server needs from its game's
mods](https://github.com/ADMG-101/ADMG-101/wiki/Playing-on-a-game-server#what-a-server-needs-from-its-games-mods) lists
every service.

A mod that draws pictures of its own on a character can tell this one how each was made. This mod provides an action
under the key `remote-screen:record-made` for that. The other mod also provides a function under its own id and the name
`make-picture`, which makes the picture again on a player's PC. `tools/server-screens/ServerScreensCheck.cs` does both.

## Installing

A server set up from the ADMG-101 launcher gets the mod by itself. For any other server, download
`remote-screen-<version>.zip` from [Releases](https://github.com/WeAreAllYokoi/remote-screen/releases) and put it in the
server's `mods` folder. Players install nothing: their launcher downloads the server's mods when they join.

## Building

You need the .NET 10 SDK. The mod compiles against `ADMG101.ModApi` and `EmeraldExpansion.Sdk`, from the ADMG-101
organization's GitHub Packages. Set `ADMG_PACKAGES_USER` to a GitHub user name that can read them and
`ADMG_PACKAGES_TOKEN` to a personal access token (classic) of theirs with the `read:packages` scope. Then

```text
dotnet build remote-screen.csproj -c Release
```

makes `bin/Release/net10.0/package/remote-screen-<version>.zip`, which holds only `mod.json` and `remote-screen.dll`.
The tests need no game:

```text
dotnet test tests/RemoteScreen.Tests.csproj
```

`tools/server-screens` is a test for whoever changes this mod. It checks the screens that show the player's character,
on a server and on the PC of a player who joined it. It needs a prepared game, your own ROM and a checkout of
[ADMG-101](https://github.com/ADMG-101/ADMG-101). The top of `server_screens.py` says how to run it.

## License

MIT. See [LICENSE](LICENSE). Pokémon is a trademark of Nintendo, and this project isn't affiliated with Nintendo, Game
Freak or The Pokémon Company.
