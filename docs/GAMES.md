# Game detection

<!-- After adding a game: node tools/discord-icons.mjs fetches its picture for the Discord status -->

WrenClip notes with every clip and every recording which game it belongs to. The list of games is our own: `games/games.txt`.
Only games from this list count. Nothing is guessed: a clip of any other program has no game.

## How a game is recognized
The first answer counts:

1. What you decided for this program (`game_programs` in the database).
2. Programs that are never a game: launchers, browsers, players, recorders (key `-` in the list), and unknown programs whose file is
   called something like “launcher”, “setup” or “updater”.
3. Steam: the note `appmanifest_….acf` next to the game says which game is in the folder.
4. The list, by the name of the program file. It does not matter which launcher the game comes from.
5. Epic (manifests), GOG (`goggame-….info`), Battle.net, Rockstar, EA and Ubisoft (Windows' list of installed programs), Xbox, Riot
   and others by their folders. They only tell the name, the game must be in the list.

Looked at are the program in front and the last one that filled the monitor and still does. With a recording, both its start and its end count.
In the gallery every clip can be assigned to another game of the list (right click, “Assign game …”). Such a choice is never changed again.

## Logo
The logo is the icon of the installed game. If the game is not installed on this computer, only its name is shown.

## Anti-cheat
WrenClip only asks Windows for the path of the program and reads files on the disk.
It never opens the process of a game, reads its memory or loads anything into it.

## Adding a game
One line in `games/games.txt`:

```
key | name | program files, separated by commas | Steam numbers (optional)
```

- The key stays forever, clips are stored with it. Small letters, digits and `-`.
- If several games use the same file name, write the folder in front: `Half-Life 2/hl2.exe`.
- Increase `version`, then run `node tools/check-games.mjs`.

Once the file is in the branch `main` on GitHub, everybody receives it with the next update check, without a new version of WrenClip.
Clips of a game that was unknown until then get their game by themselves.

## Tests
`WrenClipEncoder.exe --test-games`, and `WrenClipEncoder.exe --identify "D:\Games\game.exe"` says what WrenClip makes of a program.
`WRENCLIP_GAMES_FEED` (address or file) replaces the source of the list.
