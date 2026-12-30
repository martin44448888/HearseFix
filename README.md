# Hearse Fix

A Cities: Skylines II code mod that removes dead cims no hearse can ever reach, and the "Waiting for a hearse" icons that come with them.

- **Paradox Mods:** https://mods.paradoxplaza.com/mods/165080/Windows
- **Forum thread:** https://forum.paradoxplaza.com/forum/threads/hearse-fix-clears-dead-cims-no-hearse-will-ever-reach.1947225/

To play with it, subscribe on Paradox Mods. This repository is the source code.

![Hearse Fix](HearseFix/Properties/thumbnail.png)

## The bug

When a cim dies, the game looks for a road route from a cemetery or crematorium with a free hearse to the body. For a few specific buildings that route is never found, even with free hearses nearby. The game keeps trying, less and less often, forever. There are also "ghost" bodies with no location at all, which no hearse can ever find.

## What the mod does

It removes those bodies the way a cemetery does when it processes one. It is **not a corpse remover**: without a working cemetery, or when a hearse was sent and got lost in traffic, the automatic fix leaves the dead where they are.

- **Remove stuck dead automatically** (on by default), after a wait of 1 to 6 in-game months (3 by default).
- **Remove long-waiting dead now**: a button for every body that has waited that long, whatever the reason. It asks first.
- **Scan**: lists every dead cim waiting for a hearse and which ones are stuck; the full report goes to the `HearseFix` log.
- **Game version lock**: the fix only runs on game versions it has been checked against. On a new patch it switches off (scanning still works) until the mod is updated.
- Nothing is stored in the save; safe to remove at any time.

## Under the hood

Everything is in `HearseFixSystem.cs`. It counts failed hearse searches, but only while a deathcare building that may serve the body (district limits included) had a hearse to send, and starts over whenever a hearse is assigned. A stuck body gets `Deleted` on the citizen, as the game's own deathcare does, and the game cleans up the rest, icon included. It doesn't replace or patch any game system.

Dead cims stuck inside a hospital are a different bug, handled by the mod Stuck Patients Fix.

## Building

1. Install the Cities: Skylines II modding toolchain from the game (Options › Modding).
2. Open `HearseFix.slnx` in Visual Studio 2022 (17.13 or newer) or later.
3. Build. The toolchain copies the build into the game's local `Mods` folder.

## License

MIT, see [LICENSE](LICENSE). Feel free to learn from it or reuse it.

This mod was created with the assistance of AI.
