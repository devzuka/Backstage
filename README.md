# Backstage

Backstage sets up your Windows PC when a game starts and puts everything back when you quit.

If you play on a TV, your monitors stay on for nothing and your background apps keep using memory. Backstage switches to the screen you play on, turns the others off, and closes, freezes or slows down the apps you pick.

![Backstage's home page with example games and screens](screenshot.png)

## Download

Get `Backstage.zip` from [Releases](../../releases/latest), unzip it anywhere you like and run `Backstage.exe`. There's nothing else to install. It was made and tested on 64-bit Windows 11. Windows 10 hasn't been tested.

The app isn't code signed, so Windows may show a "Windows protected your PC" warning the first time. If you'd rather not run a download from a stranger, you can build it yourself with the steps below.

## Getting started

1. On **Games**, press **Find my games**. It looks for Steam, Epic, GOG, Xbox and Riot games. You can add anything else by hand.
2. On **Settings**, choose the screen you play on.
3. On **Apps**, choose what happens to each background app. Everything is left on until you change it.
4. On **Home**, press **Test screen**. It switches your picture and sound for 10 seconds, then switches back.

After that, start a game however you normally do.

## When it asks

Games on your list turn game mode on by themselves. You can change that to "Ask me first" on **Settings**.

If you open a game that isn't on your list, a small pop-up asks whether to turn game mode on. Say yes and the game is added to your list. If you haven't been in a game for 10 minutes while game mode is on, Backstage asks whether to turn it off. It won't turn off by itself while the game is still open.

The pop-up doesn't take the keyboard away from your game. Pressing Ctrl+Alt+G answers yes.

You can also use a controller. Hold View and Menu for 1 second to say yes to a pop-up, or for 3 seconds at any other time to bring one up. On PlayStation controllers, use Create (or Share) and Options. If another program hides your controller from Windows, Backstage can't see it either.

To spot a game, Backstage checks the program's file path, whether it fills the screen, how much it uses the graphics card, and the list of games Windows keeps for Game Bar. It doesn't read the game's memory.

## What it can do

- Turn off your other screens, or keep them on and make one the main screen
- Move sound to the screen you play on
- Turn on HDR and the fastest refresh rate while you play
- Pause some Windows services, if you run it as administrator
- Use a different screen for each game
- Treat apps differently for one game, such as keeping your voice chat on (press More next to the game, then Choose apps for this game)
- Turn your TV on when a game starts
- Make desktop shortcuts that set up your PC and then start the game

Backstage asks apps to close the way Windows does when it shuts down. An app with unsaved work stays open unless you tell Backstage to close it anyway. Windows, security, anti-cheat and driver software isn't listed and is never touched.

If Backstage crashes during a game, it restarts and puts your screens and apps back.

## Turning your TV on

On **Settings**, press **Set up** next to "Turn my TV on" while the TV is on. Backstage looks for it on your home network and remembers it.

The TV has to allow this. On LG TVs the setting is called "Turn on via Wi-Fi", under "TV On With Mobile", and it's needed even if the TV uses a network cable. Other brands often call it Wake on LAN. Backstage doesn't turn the TV off afterwards.

## If something looks wrong

If your screens don't come back, press Ctrl+Alt+G. You can also press Win+P and choose Extend, or restart Windows to get your normal layout back.

Errors are written to `data\problems.log`, next to `Backstage.exe`.

## Your data

Backstage doesn't send your games, apps or settings anywhere. It only goes online if you let it check for new versions. It then asks GitHub once a day for the newest version number, and GitHub sees your IP address as it would for any visitor. It never downloads or installs anything. Finding your TV and turning it on stays on your home network.

Your games, apps and settings are saved in a `data` folder next to `Backstage.exe`, so check that folder before you share your copy with anyone.

## Building it

You need the .NET SDK, version 10 or later.

    dotnet publish src -c Release --self-contained -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -o app

The tests use dummy apps and a pretend desktop, so they don't close your apps or switch your screens:

    dotnet build tests/Dummy -c Release -o out/dummy
    dotnet build tests/Tests -c Release -o out/tests
    out/tests/Backstage.Tests.exe apps <full path to out/dummy> <full path to an empty folder>

Run it again with `asking` and `extras` in place of `apps` for the other two groups.

## License

Backstage is under the [MIT License](LICENSE). The Red Hat Display and Red Hat Text fonts it includes are under the [SIL Open Font License](src/Assets/OFL.txt).
