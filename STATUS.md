# Echo Portals: status

*Last updated: December 21, 2026*

This page says where Echo Portals stands: what has been tested, what hasn't, and what comes next. It is updated whenever that changes.

## Current version

**Stable: [v0.2.6](https://github.com/NexRushVr/echo-portals/releases/tag/v0.2.6).** It has everything from v0.2.6-beta.1 and beta.2. There is no beta right now.

Get it from GitHub or VCC/ALCOM. BOOTH and Jinxxy are updated after GitHub, so check the version shown there. Not sure if you need it? The [README table](README.md#which-version-should-i-use) shows which setups were broken in v0.2.4.

## What v0.2.6 fixes, and where it was tested

| Fix | Tested in Unity | Tested in VRChat |
|---|---|---|
| Marshmallow PB: the copy's breasts no longer fold into its chest | yes | yes |
| SPS with write defaults on: Echo's menu toggles turn off again | yes | not yet |
| Write defaults mixed on and off: Echo's menu toggles turn off again | yes, in the setups we tested | not yet |
| Poiyomi: your own Dissolve animations (fades, wipes) keep working | yes | not yet |
| Blue ring cutting your own body after Portal Off and On | yes | not yet |
| Portal parts left switched on in your scene are switched off when you build, with a warning | yes | not yet |
| Outfits attached with Modular Avatar no longer stretch on your copy | yes, Poiyomi and lilToon | not yet |

"Tested in Unity" means the automated test runs in Unity passed, and the test avatars without these problems still looked and moved the same in the checks we ran.

For the Modular Avatar fix, the copy was checked against the avatar point by point in a posed play-mode build with Modular Avatar 1.18.7: renamed bones, extra outfit bones and outfits fitted to the body, each with and without Marshmallow PB (on lilToon, a stand-in that sets up the bones the way Marshmallow PB does). The same tests on v0.2.6-beta.1 show the old bug, so the tests do catch it.

**Outfits attached with VRCFury (Armature Link)** were checked the same way on Poiyomi and lilToon. The copy matches in v0.2.6. In v0.2.4 it also matched, except with Marshmallow PB on Poiyomi, where the copy's chest was bent (the Marshmallow PB fix above).

## Good to know

- **Some Modular Avatar outfits need one Remove + Install:** outfits whose bones were moved or scaled to fit, or whose extra bones share a name with one of your avatar's bones. A plain rebuild isn't enough for these. Back up first and follow the steps under [Remove + Install](README.md#which-version-should-i-use): Remove restores the recorded renderer settings and material and controller assignments, and a fitted outfit can add many constraints.
- **Coming from v0.2.4 or older,** the first build upgrades Echo's own copies of your Poiyomi materials, and that change stays even if the build fails. Echo backs them up first. The README explains it under [Updating from 0.2.5 or older](README.md#updating-from-025-or-older).
- **The first build after updating may add numbered material files** to Echo's build cache. This is expected. Rebuilding with the same materials reuses them.
- **Going back to v0.2.4:** restore your full project backup from before the update. If you go back by hand, follow [Updating from 0.2.5 or older](README.md#updating-from-025-or-older) before you enter play mode again. Reinstalling the old package alone isn't enough.

## What comes next

- VRChat tests of the fixes above. This page is updated as they come in.
- From the README's "Coming next": the clone's face going through its blue ring cleanly, throwing portals, and lighter performance.

## Report a problem

[Open an issue](https://github.com/NexRushVr/echo-portals/issues). Say which version you use, which shader (Poiyomi or lilToon), and whether your outfits use Modular Avatar or VRCFury. Paste the Console lines that start with `[Portal]` or `[Echo Portals]`, with private names and folder paths taken out.
