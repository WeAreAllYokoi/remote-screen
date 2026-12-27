"""Checks that a player on a server sees their own character on the game's screens as the server's game draws it.

A server never sends a picture: it says how each piece was made, and the player's PC makes it again. For each screen this
runs a private server on this PC and compares:
  1. what the server's game drew with what can be rebuilt from what it would send (the server's --check-screen): every pixel
     has to be the same, and
  2. what the server's game drew with the screen of a player who joined (the claude-play bot): every pixel has to be the
     same, but for differences too small to see (up to 8 of 255 in red, green or blue). On the Battle Dome card that is
     only the character's part of the screen.

In a checkout of ADMG-101:

    dotnet build src/ADMG101.GameServer -c Release
    dotnet build tools/claude-play/ADMG101.ClaudePlay.Bot -c Release
    dotnet build tools/frame-compare -c Release

Then in this repository:

    dotnet build remote-screen.csproj -c Release
    dotnet build tools/server-screens -c Release
    python tools/server-screens/server_screens.py --admg <the ADMG-101 checkout> --rom <game.admgrom> --game-assembly <EmeraldExpansion.GameFunctions.dll>
        --game <game id> --save <a save that continues on a map> --out <new folder> [--screen <name>]... [--mod <mod.zip>]...

--server, --bot, --compare, --screen-mod and --check name builds that aren't in the places the commands above put them. --mod adds a mod
that changes how characters look. The folder keeps the pictures and logs. A screen that differs also keeps its raw frames and
saves, up to about 250 MB, but not the copies of the ROM. Exits 1 if any screen differs. Ending Python from Task Manager leaves
its ADMG101.GameServer.exe and ADMG101.ClaudePlay.Bot.exe processes running and all their files in the folder. End those
processes too, then delete the folder.
"""

import argparse
import concurrent.futures
import filecmp
import glob
import hashlib
import json
import os
import re
import shutil
import socket
import subprocess
import sys
import time

ROOT = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
NO_WINDOW = getattr(subprocess, "CREATE_NO_WINDOW", 0)
BOY, GIRL = 0, 1
# struct CharacterLook (admg_character_look.h): a byte for each of the 18 choices of enum CharacterChoice, then 2 of padding
LOOKS = {
    BOY: "0000000000000000000000000000000000000000",
    GIRL: "0002030004010603020401020000000000000000",
}
# A press of A for 4 frames every 75 goes through the title and the menu to the map
TITLE = [(119, None)] + [(4, "A"), (71, None)] * 15 + [(300, None)]
# After R opens the screen: the frames until it can be compared, with the buttons that go on from there
SCREENS = {
    "trainer-card": [(500, None)],
    "booth": [(400, None)],
    "hall-of-fame": [(800, None)],
    "region-map": [(500, None)],
    "pokedex-size": [
        (250, None),
        (4, "A"),
        (200, None),
        (4, "RIGHT"),
        (30, None),
        (4, "RIGHT"),
        (30, None),
        (4, "A"),
        (290, None),
    ],
    "frontier-map": [(200, None), (4, "A"), (300, None)],
    "elite-four-opening": [(150, None)],
    "dome-card": [(400, None)],
    "mod-picture": [(500, None)],
}
# On these the whole picture moves, so the one compared is on screen for one frame, which a busy PC can skip
MOVING = {"elite-four-opening"}
# On these only the character's part of the player's screen is compared: x, y, width, height. The rest of the Dome card differs
# from one run to the next: its background and Pokémon move, and its text describes a tournament drawn at random.
PARTS = {"dome-card": [8, 32, 68, 64]}
SECONDS = 150
# Where each build is: in this repository, or in the ADMG-101 checkout --admg names
BUILDS = {
    "server": (None, "src/ADMG101.GameServer/bin/Release/**/ADMG101.GameServer.exe"),
    "bot": (None, "tools/claude-play/ADMG101.ClaudePlay.Bot/bin/Release/**/ADMG101.ClaudePlay.Bot.exe"),
    "compare": (None, "tools/frame-compare/bin/Release/**/frame-compare.exe"),
    "screen-mod": (ROOT, "bin/Release/**/package/remote-screen-*.zip"),
    "check": (ROOT, "tools/server-screens/bin/Release/**/package/server-screens-check.zip"),
}


def newest(root, pattern):
    """The newest build of a file under a repository, or None."""
    found = glob.glob(os.path.join(glob.escape(root), pattern), recursive=True) if root else []
    return max(found, key=os.path.getmtime) if found else None


def write_timeline(options, path):
    """The empty input timeline the server needs."""
    header = {
        "type": "header",
        "format": "admg101-input-timeline",
        "version": 1,
        "build": {
            "gameId": options.game,
            "romSha1": options.rom_sha1,
            "profileRevision": "",
            "gameAssembly": "",
            "gameAssemblySha256": "",
            "functionCount": 0,
            "hostVersion": "",
        },
        "rtcStartUtc": "2000-01-01T00:00:00Z",
        "checkpointEvery": 60,
        "startSaves": [],
        "mods": [],
    }
    lines = [
        header,
        {"type": "input", "frame": 0, "buttons": "None"},
        {"type": "end", "frame": 9000, "reason": "generated"},
    ]
    with open(path, "w", encoding="utf-8", newline="\n") as f:
        f.writelines(json.dumps(line) + "\n" for line in lines)


def the_same(tries):
    return "the same" if tries == 1 else f"the same, on try {tries}"


def free_port():
    with socket.socket() as s:
        s.bind(("127.0.0.1", 0))
        return s.getsockname()[1]


def delete_copies(folder, original):
    """Deletes every file under a folder that is the same as the original, whatever its name."""
    for parent, _, files in os.walk(folder):
        for file in files:
            path = os.path.join(parent, file)
            if filecmp.cmp(path, original, shallow=False):
                os.remove(path)


class Case:
    """One screen with one character."""

    def __init__(self, options, screen, gender):
        self.options, self.screen, self.gender = options, screen, gender
        self.name = f"{screen}-{'girl' if gender else 'boy'}"
        self.folder = os.path.join(options.out, self.name)
        self.steps = [*TITLE, (4, "R"), *SCREENS[screen]]
        self.last = sum(frames for frames, _ in self.steps)
        self.env = dict(
            os.environ,
            SERVER_SCREENS_SCREEN=screen,
            SERVER_SCREENS_GENDER=str(gender),
            SERVER_SCREENS_LOOK=LOOKS[gender],
        )
        self.mods = [options.check, options.screen_mod, *options.mod]
        self.tries = 0
        self.not_deleted = []

    def path(self, *parts):
        return os.path.join(self.folder, *parts)

    def server(self, part, *arguments):
        """Starts the server for one part of the case, with its log in <part>.log."""
        out = self.path(part)
        os.makedirs(os.path.join(out, "mods"))
        for mod in self.mods:
            shutil.copy(mod, os.path.join(out, "mods"))
        timeline = os.path.join(out, "timeline.jsonl")
        write_timeline(self.options, timeline)
        command = [self.options.server, "--out", out, "--rom", self.options.rom]
        command += ["--game-assembly", self.options.game_assembly, "--timeline", timeline]
        command += ["--mods", os.path.join(out, "mods"), "--settings", os.path.join(out, "settings")]
        command += ["--save-store", os.path.join(out, "saves.db"), *arguments]
        with open(self.path(part + ".log"), "w", encoding="utf-8") as log:
            return subprocess.Popen(command, env=self.env, stdout=log, stderr=log, creationflags=NO_WINDOW)

    def log(self, part):
        with open(self.path(part + ".log"), encoding="utf-8", errors="replace") as f:
            return f.read()

    def check_rebuilt(self):
        """What the game drew against what can be rebuilt from what a player would be sent, at every change of the picture."""
        os.makedirs(self.folder)
        with open(self.path("keys.input"), "w", encoding="utf-8", newline="\n") as f:
            f.writelines(f"{frames} {buttons or 'none'}\n" for frames, buttons in self.steps)
        process = self.server(
            "rebuilt",
            *("--games", "1", "--frames", str(self.last + 60), "--start-save", self.options.save),
            *("--input", "p1@1", self.path("keys.input")),
            *("--check-screen", f"p1@1-{self.last}", self.path("rebuilt", "check")),
        )
        try:
            code = process.wait(SECONDS)
        finally:
            process.kill()
            process.wait()
        if code != 0:
            return f"the server exited with code {code}"
        if not re.search(r"server-screens-check\] drawn", self.log("rebuilt")):
            return "the game never drew the character, so nothing was checked"
        check = self.path("rebuilt", "check")
        command = [
            self.options.compare,
            os.path.join(check, "frames"),
            os.path.join(check, "rebuilt"),
            self.path("compare"),
        ]
        compared = subprocess.run(
            [*command, "--png", str(self.last), "--png-differing"],
            capture_output=True,
            text=True,
            creationflags=NO_WINDOW,
        )
        return None if compared.returncode == 0 else (compared.stdout + compared.stderr).strip()

    def write_script(self):
        steps = [
            {"do": "press", "buttons": buttons, "frames": frames} if buttons else {"do": "wait", "frames": frames}
            for frames, buttons in self.steps
        ]
        # The player's screen comes a little after the server's, so the first steps end early and the picture is waited for
        steps[-1]["frames"] = max(1, steps[-1]["frames"] - 60)
        image = f"p1-{self.last:06}-game.png"
        shutil.copy(self.path("compare", image), self.folder)
        steps += [
            {
                "do": "waitPicture",
                "image": image,
                "tolerance": 0,
                "frames": 600,
                "region": PARTS.get(self.screen, [0, 0, 240, 160]),
            },
            {"do": "screenshot", "name": "joined"},
        ]
        with open(self.path("script.json"), "w", encoding="utf-8") as f:
            json.dump({"name": self.name, "timeoutFrames": self.last + 1500, "steps": steps}, f, indent=1)

    def check_joined(self):
        """What the game drew against the screen of a player who joined the server."""
        self.write_script()
        for attempt in range(1, 4 if self.screen in MOVING else 2):
            problem = self.join(f"joined-{attempt}", f"player-{attempt}")
            if problem is None:
                self.tries = attempt
                break
        return problem

    def join(self, part, player):
        mods = self.path(player, "mods")
        os.makedirs(mods)
        for mod in self.mods:
            shutil.copy(mod, mods)
        process = self.server(
            part,
            *("--games", "0", "--listen", str(free_port()), "--start-save-for", "a", self.options.save),
            *("--server-id", "server-screens"),
        )
        try:
            deadline = time.monotonic() + SECONDS
            while not (
                ready := re.search(r"Taking players on port (\d+), certificate ([0-9a-fA-F]+)\.", self.log(part))
            ):
                if process.poll() is not None or time.monotonic() > deadline:
                    return "the server didn't take players"
                time.sleep(0.25)
            command = [self.options.bot, "--script", self.path("script.json"), "--game", self.options.game]
            command += ["--rom", self.options.rom, "--game-assembly", self.options.game_assembly]
            command += ["--user-data", self.path(player), "--server", f"127.0.0.1:{ready[1]}/{ready[2]}/a/a/0"]
            with open(self.path(player + ".log"), "w", encoding="utf-8") as log:
                code = subprocess.run(
                    command, stdout=log, stderr=log, timeout=SECONDS, creationflags=NO_WINDOW
                ).returncode
        finally:
            process.kill()
            process.wait()
        for shot in glob.glob(os.path.join(glob.escape(self.path(player)), "scenarios", "*", "*.png")):
            shutil.copy(shot, self.folder)
        return None if code == 0 else f"the player's screen never matched (exit code {code}; see {player}.log)"

    def clean(self, passed):
        """Deletes what the server and the player left. A screen that differs keeps all but its copies of the ROM."""
        names = ("rebuilt", "joined-*", "player-*")
        for part in [p for name in names for p in glob.glob(os.path.join(glob.escape(self.folder), name, ""))]:
            try:
                if passed:
                    shutil.rmtree(part)
                else:
                    # A copy is named after what the ROM holds, so its extension can differ from --rom's
                    delete_copies(part, self.options.rom)
            except OSError as error:
                self.not_deleted.append(f"{part}: {error}")

    def run(self):
        problem = None
        for check in (self.check_rebuilt, self.check_joined):
            try:
                problem = check()
            except (OSError, subprocess.TimeoutExpired) as error:
                problem = str(error)
            if problem:
                problem = f"{check.__name__}: {problem}"
                break
        self.clean(problem is None)
        return problem


def main():
    # A path with letters the output's encoding lacks is printed with escapes instead of ending the run
    sys.stdout.reconfigure(errors="backslashreplace")
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    for name in ("rom", "game-assembly", "game", "save", "out"):
        parser.add_argument("--" + name, required=True)
    parser.add_argument("--screen", action="append", choices=SCREENS, help="one screen instead of all")
    parser.add_argument("--mod", action="append", default=[])
    parser.add_argument("--games", type=int, default=2, help="how many screens to check at the same time")
    parser.add_argument("--admg", default=os.environ.get("AdmgPlatformRoot"), help="the ADMG-101 checkout")
    for name in BUILDS:
        parser.add_argument("--" + name)
    options = parser.parse_args()
    for name, (root, pattern) in BUILDS.items():
        setting = name.replace("-", "_")
        setattr(options, setting, getattr(options, setting) or newest(root or options.admg, pattern))
        if not getattr(options, setting):
            parser.error(f"there's no build for --{name}; the commands at the top of this file make them")
    for name in ("rom", "game_assembly", "save", "out", *(name.replace("-", "_") for name in BUILDS)):
        setattr(options, name, os.path.abspath(getattr(options, name)))
    with open(options.rom, "rb") as f:
        options.rom_sha1 = hashlib.file_digest(f, "sha1").hexdigest()
    options.mod = [os.path.abspath(mod) for mod in options.mod]

    os.makedirs(options.out)
    cases = [Case(options, screen, gender) for screen in options.screen or SCREENS for gender in (BOY, GIRL)]
    failed = 0
    with concurrent.futures.ThreadPoolExecutor(options.games) as pool:
        for case, problem in zip(cases, pool.map(Case.run, cases)):
            failed += problem is not None
            print(f"{case.name}: {problem or the_same(case.tries)}", flush=True)
            for left in case.not_deleted:
                print(f"  couldn't delete everything in {left}", flush=True)
    print(f"{len(cases) - failed} of {len(cases)} the same")
    return 1 if failed else 0


if __name__ == "__main__":
    sys.exit(main())
