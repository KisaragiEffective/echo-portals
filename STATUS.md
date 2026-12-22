# Echo Portals: status

*Last updated: December 22, 2026*

This page says where Echo Portals stands: what has been tested, what hasn't, and what comes next. It is updated whenever that changes.

## Current version

**Stable: [v0.2.7](https://github.com/NexRushVr/echo-portals/releases/tag/v0.2.7).** The cut now follows your avatar's size. It stayed at the ring in Unity tests at different avatar sizes; VRChat testing is still needed. It also has clearer messages and one safer repair, and everything from v0.2.6.

Get the stable version from GitHub or VCC/ALCOM. BOOTH and Jinxxy are updated after GitHub, so check the version shown there. Not sure if you need it? The [README table](README.md#which-version-should-i-use) shows which setups were broken in v0.2.4.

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

## What v0.2.7 changes, and where it was tested

| Change | Tested in Unity | Tested in VRChat |
|---|---|---|
| The cut follows the avatar's size in Unity, and is made to follow height changes in VRChat. With the previous code, it missed the ring by about 25 cm at 95% size and 2.5 m at half size | yes, on a Poiyomi avatar with Marshmallow PB and on a lilToon avatar, from half to double size | not yet |
| The installer and the check list rigid parts with Poiyomi or lilToon materials that don't go through | yes | not needed, Unity only |
| The build gives fewer false "may still fade out" warnings | yes, on an avatar with Marshmallow PB and in made-up test cases | not needed, Unity only |
| If Echo detects that an outfit's bone order or weights have changed, it skips the repair and names the part in the build log. The copy may still look wrong | yes, in a made-up test case | not yet |

The avatars we tested (Poiyomi and lilToon, one with Modular Avatar outfits, one with Marshmallow PB) passed the same checks as with v0.2.6.

We ran the Modular Avatar outfit, rigid part and material warning tests on the finished v0.2.7 code. We also tested Modular Avatar outfits at half and double size on a lilToon avatar.

For the size fix, the cut was compared with the ring point by point on you and on the copy. Except for the scaled-parent problem below, the cut stayed within 0.01 mm of the ring. The same test on the older code shows the bug. The clone, full portaling, a second orange ring and *Swap direction* were checked at half and double size.

## Good to know

- **In v0.2.6 and older, the cut can miss the ring when your avatar changes size.** We measured this in Unity. Update to v0.2.7, then build and upload again. If the cut still misses the ring in VRChat after you change your height, please tell us.
- **Modular Avatar 1.18.7 and scaled parents:** if the avatar sits under a scaled object in your scene, Modular Avatar can shrink it in play mode, and the cut then misses the ring. Move the avatar out of that object before you test.
- **Rigid parts don't go through the portal.** Rigid parts such as glasses and horns (a plain Mesh Renderer) stay whole on you and are missing from the copy. This is the same in every version so far.
- **Skinned parts without bones disappear from you once Echo is installed,** even with the portal off. This is rare; we saw it on a prop's magazine. It's the same in every version so far, and a fix is in the works. To get the part back, remove Echo Portals from the avatar.
- **Some parts that aren't attached to your avatar's main skeleton,** such as some helmets, can show up at the ring instead of on the copy.
- **"No fragment program found":** one user reports that the build stops with this error on Poiyomi Pro 11. We can't reproduce it with the standard shader types in 11.0.42, so a modified shader is possible. From v0.2.7 on, the error names the material and the shader. If you see it, please send us the full `Logs/EchoPortals/last-build.txt`.
- **Some Modular Avatar outfits need one Remove + Install:** outfits whose bones were moved or scaled to fit, or whose extra bones share a name with one of your avatar's bones. A plain rebuild isn't enough for these. Back up first and follow the steps under [Remove + Install](README.md#which-version-should-i-use): Remove restores the recorded renderer settings and material and controller assignments, and a fitted outfit can add many constraints.
- **Coming from v0.2.4 or older,** the first build upgrades Echo's own copies of your Poiyomi materials, and that change stays even if the build fails. Echo backs them up first. The README explains it under [Updating from 0.2.5 or older](README.md#updating-from-025-or-older).
- **The first build after updating may add numbered material files** to Echo's build cache. This is expected. Rebuilding with the same materials reuses them.
- **Going back to v0.2.4:** restore your full project backup from before the update. If you go back by hand, follow [Updating from 0.2.5 or older](README.md#updating-from-025-or-older) before you enter play mode again. Reinstalling the old package alone isn't enough.

## What comes next

- VRChat tests of the fixes above. This page is updated as they come in.
- Rigid parts (glasses, horns, armour) going through the portal, as an option you turn on per part.
- From the README's "Coming next": the clone's face going through its blue ring cleanly, throwing portals, and lighter performance.

## Report a problem

[Open an issue](https://github.com/NexRushVr/echo-portals/issues). Say which version you use, which shader (Poiyomi or lilToon), and whether your outfits use Modular Avatar or VRCFury. Paste the Console lines that start with `[Portal]` or `[Echo Portals]`, with private names and folder paths taken out.
