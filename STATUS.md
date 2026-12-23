# Echo Portals: status

*Last updated: December 23, 2026*

This page says where Echo Portals stands: what has been tested, what hasn't, and what comes next. It is updated whenever that changes.

## Current version

**Stable: [v0.2.10](https://github.com/NexRushVr/echo-portals/releases/tag/v0.2.10).** Fixes four problems on avatars that also have Echo Easy clones. Otherwise the same as v0.2.9: SPS 3 avatars build again and the plug bends at the exit, several problems with toys and sockets are fixed, Modular Avatar outfits with a Mesh Cutter and a Bone Proxy no longer stretch, and the copy has the right size when your avatar's *Armature* object is scaled. Tested in Unity, not in VRChat yet. There is no newer beta at the moment.

If something is worse for you than in v0.2.9, go back to it (the [release notes](https://github.com/NexRushVr/echo-portals/releases/tag/v0.2.10) say how) and please tell us.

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

## What v0.2.8 changes, and where it was tested

| Change | Tested in Unity | Tested in VRChat |
|---|---|---|
| Helmets, weapons and other parts outside the main skeleton follow on the portal copy | yes, on an avatar with a helmet, a rifle and other gear: 7 parts at 5 destinations | not yet |
| You can send rigid parts and skinned parts without bones through the portal (Planner, off by default) | yes: a back panel, night vision, a rifle attachment and two magazines at two orange exits, with holster, hand and world positions | not yet |
| Skinned parts without bones no longer disappear from you | yes, on two magazines | not yet |
| Two menu toggles on nested objects of one part: the copy now follows both | yes, 27 of 27 checks | not yet |
| A *Portal* object with a scale other than 1 is built at scale 1, with a warning | yes | not needed, build only |

In these tests the parts on the copy were within 0.01 mm of where they are on you. We also rebuilt two other avatars without such parts, one on Poiyomi and one on lilToon, and they came out as before.

## What v0.2.9 changes, and where it was tested

| Change | Tested in Unity | Tested in VRChat |
|---|---|---|
| SPS 3: an avatar with a plug in a Poiyomi body mesh builds again | yes, with VRCFury 1.1563.0 | not yet |
| Plain toy meshes, and toys that hang only on bones below the plug's object, go through the portal with their plug. Before, the toy stayed on you | yes, with VRCFury 1.1437.0 and 1.1563.0 | not yet |
| Two sockets with the same name each have their own switch. Before, the wrong one could go through | yes, both versions | not yet |
| Two sockets on one object: both go through. Before, the second was left out | yes, both versions | not yet |
| A socket or plug right on a body bone: its copy is off until you go through. Before, it was on as soon as the portal was on | yes, a socket on the hips, both versions | not yet |
| Two sockets under one object that a menu moves: both copies follow | yes, both versions | not yet |
| A plug right next to the hips in the skeleton no longer takes every socket with it | yes, both versions | not yet |
| A plug on an object outside the skeleton comes out at the right place. Before, it could be about 1 m off | yes | not yet |
| The portal copy has the right size when the avatar's *Armature* object has a scale other than 1. The scale has to be the same on all axes and not animated. Before, the whole copy was too small or too big | yes | not yet |
| SPS 3: once you're through, the plug at the first orange exit bends toward sockets there and yours rests | yes, with VRCFury 1.1563.0 on Poiyomi and lilToon | not yet |
| An outfit with both a Modular Avatar Mesh Cutter and a Bone Proxy no longer stretches on the copy. Before, it was up to 2 m off | yes, on Poiyomi and lilToon with Modular Avatar 1.20.1 | not yet |
| Modular Avatar Scale Adjuster: the copy follows it, except on a mesh that Mesh Cutter cut and that already looked right. Before, it could be 6.6 cm off | yes, with Modular Avatar 1.20.1 | not yet |
| When Echo stops an upload, a window says why and what to do | yes | not needed, Unity only |
| The build warns when it finds a part of the copy that would stretch, and names it | yes, 80 test cases without a false alarm | not needed, Unity only |

Our test avatars without these setups came out the same as before: 27 outfit setups, and on Poiyomi one avatar without SPS, one with menu clothes, one with an SPS 2 toy and one with an SPS 2 plug in the body mesh.

One thing the tests still show: on a Poiyomi outfit with a Mesh Cutter whose original root bone Modular Avatar removes, Poiyomi effects that use the mesh's own space (such as some dissolves and gradients) can sit differently on that outfit. The build log names it. This isn't new.

## What v0.2.10 changes, and where it was tested

| Change | Tested in Unity | Tested in VRChat |
|---|---|---|
| Echo Easy clones that were on the avatar before Echo Portals: no portal copy stays visible after you swap places with a clone. A new build also fixes avatars installed with an older version | yes, with Echo Easy 0.2.5 | not yet |
| Full portaling with "Clones wear every outfit" on: the clones stay visible while you're in the orange ring | yes, with Echo Easy 0.2.5 | not yet |
| Clones added after Echo Portals: they are no longer hidden too early when they walk away from where you placed them. Before, that could happen from about 3 m on (calculated in Unity, not seen in VRChat) | yes, with Echo Easy 0.2.5 | not yet |
| A rigid part of yours that you ticked in the Planner, together with a clone you can swap places with: the upload no longer stops ("missing m_Enabled ... in EchoSwapBody_Shown") | yes, with Echo Easy 0.2.5 | not yet |

Our test avatars without clones came out the same as with v0.2.9.

## Good to know

- **The new parts cost constraints.** On our test avatar with every copy added, following the helmet and weapons took it from 1,062 to 1,364 of VRChat's 2,000. If there isn't enough room, Echo leaves those parts as before and warns you.
- **In v0.2.6 and older, the cut can miss the ring when your avatar changes size.** We measured this in Unity. Update to v0.2.7, then build and upload again. If the cut still misses the ring in VRChat after you change your height, please tell us.
- **Modular Avatar 1.18.7 and scaled parents:** if the avatar sits under a scaled object in your scene, Modular Avatar can shrink it in play mode, and the cut then misses the ring. Move the avatar out of that object before you test.
- **Rigid parts don't go through the portal in v0.2.7 and older.** Rigid parts such as glasses and horns (a plain Mesh Renderer) stay whole on you and are missing from the copy. From v0.2.8 on you can [tick them in the Planner](README.md#rigid-parts).
- **Skinned parts without bones disappear from you in v0.2.7 and older once Echo is installed,** even with the portal off. This is rare; we saw it on a prop's magazine. From v0.2.8 on they stay on you after a new build, with rare exceptions that the build log names. If you go back to v0.2.7 on an avatar you installed with v0.2.7 or older, they disappear again.
- **Some parts that aren't attached to your avatar's main skeleton,** such as some helmets, can show up at the ring instead of on the copy in v0.2.7 and older. From v0.2.8 on they follow on the copy.
- **SPS 3 isn't supported in v0.2.8 and older.** VRCFury 1.1543 and newer use SPS 3. There, the build stops when an SPS plug is part of a Poiyomi body mesh, and a plug on the portal copy stays straight. v0.2.9 builds these avatars, and the plug bends at the first orange exit too. Or use VRCFury 1.1437.0 (SPS 2): try it in a copy of your project.
- **Echo Easy on the same avatar:** with [Echo Easy 0.2.5](https://github.com/NexRushVr/echo-easy/releases/tag/v0.2.5) or newer you can add the clones and Echo Portals in any order. With 0.2.4 and older, add the clones first, then install Echo Portals. The other way round, each clone shows a second body while the portal is on. Up to v0.2.9, a portal copy could stay visible after you swapped places with a clone, with full portaling the clones could disappear while you were in the orange ring, and a clone that walked more than about 3 m could be hidden too early. In v0.2.8 and v0.2.9 the upload could also stop when you had ticked a rigid part of yours in the Planner and could swap places with a clone. v0.2.10 fixes all four. Tested in Unity with Echo Portals v0.2.8 and v0.2.9 on VRCFury 1.1563.0, with v0.2.9 also with an SPS 3 plug (a separate mesh) and socket. Not tested yet: clones together with a plug that is part of the body mesh, several plugs, or extra orange exits. With SPS 3, Echo Easy's clones have no SPS, so a toy on a clone stays straight.
- **v0.2.7 stops the upload with Echo Easy loop clones that can swap places with you** ("a non-Echo layer comes after the swap body layer"). Fixed in v0.2.8. If the avatar also has SPS, the build usually stops with the same message in v0.2.8 too, as it did in v0.2.6: remove Echo Portals from the avatar, untick "can swap" for the clones in Tools > Echo Easy, press Update clones, then install Echo Portals again. That is the workaround for Echo Easy 0.2.4. [Echo Easy 0.2.5](https://github.com/NexRushVr/echo-easy/releases/tag/v0.2.5) fixes it.
- **"No fragment program found":** we can reproduce this error with SPS 3 (see above) and an SPS plug in a Poiyomi body mesh. If that's your avatar, update to v0.2.9. Your avatar has no SPS plug, or it still stops? Please send us `Logs/EchoPortals/last-build.txt`, with private names and folder paths taken out.
- **Some Modular Avatar outfits need one Remove + Install:** outfits whose bones were moved or scaled to fit, or whose extra bones share a name with one of your avatar's bones. A plain rebuild isn't enough for these. Back up first and follow the steps under [Remove + Install](README.md#which-version-should-i-use): Remove restores the recorded renderer settings and material and controller assignments, and a fitted outfit can add many constraints.
- **Updated, but it still behaves like the old version?** When we updated from v0.2.6 to v0.2.7 with the `.unitypackage`, Unity kept running the old code. The official VCC may be affected too; we haven't tested that. Updating to v0.2.8 or newer fixes it. To check, build once and look at the first lines of `Logs/EchoPortals/last-build.txt`: `tool` shows the version that really ran. If it's older than the one you installed, right-click the whole Echo Portals folder in Unity's Project window, choose **Reimport** and build again.
- **Coming from v0.2.4 or older,** the first build upgrades Echo's own copies of your Poiyomi materials, and that change stays even if the build fails. Echo backs them up first. The README explains it under [Updating from 0.2.5 or older](README.md#updating-from-025-or-older).
- **The first build after updating may add numbered material files** to Echo's build cache. This is expected. Rebuilding with the same materials reuses them.
- **Going back to v0.2.4:** restore your full project backup from before the update. If you go back by hand, follow [Updating from 0.2.5 or older](README.md#updating-from-025-or-older) before you enter play mode again. Reinstalling the old package alone isn't enough.

## What comes next

- VRChat tests of the fixes above. This page is updated as they come in.
- SPS 3 plugs at extra orange exits, on the clone and with full portaling.
- Parts that Modular Avatar cuts away on you disappear on every copy too.
- Rigid parts together with a clone or full portaling.
- From the README's "Coming next": the clone's face going through its blue ring cleanly, throwing portals, and lighter performance.

## Report a problem

[Open an issue](https://github.com/NexRushVr/echo-portals/issues). Say which version you use, which shader (Poiyomi or lilToon), and whether your outfits use Modular Avatar or VRCFury. Paste the Console lines that start with `[Portal]` or `[Echo Portals]`, with private names and folder paths taken out.
