# Echo Portals

**Two portals for your VRChat avatar that you place with your own hands. Reach into the blue one and you come out of the orange one.** Will be free and open source (MIT).

**Status: early prototype. The code isn't published yet.** It works in game on the test avatar, and people in the instance
see it too. This repo is here first so you can **star or watch it** and hear when the first release is out.

![The two rings with their in/out arrows and level gauges](docs/rings.png)

## What it does today

- **Place the rings with your hands.** Turn on *Place A* and the blue ring rides just in front of your right palm; turn it
  off and the ring stays where it is in the world. *Place B* does the same for the orange ring with your left hand.
  Walls, floor, ceiling, any angle.
- **Reach through.** Whatever goes into the blue ring comes out of the orange one. Only what's inside the ring is cut,
  so your other arm right next to it stays normal.
- **Your face comes through.** Face tracking, talking and blinking carry over to the side that comes out, and menu
  changes (like hair colour) follow along.
- **See-through window** (only you see it): look into one ring and you see out of the other.
- **Setup helpers:** an arrow in each ring shows the way in and the way out, and a level gauge on each ring turns green
  when it's straight.
- **Menu:** Portal On, Place A, Place B, Upright (keep the rings standing straight), Window.

## Requirements (planned for the first release)

- A PC avatar in the Unity 2022.3 version VRChat uses, with the **VRChat Avatars SDK** (tested with 3.10.6).
- [VRCFury](https://vrcfury.com) (free, tested with 1.1437.0).
- [Poiyomi](https://www.poiyomi.com) shaders on every part of the avatar that should go through the portal.
  Tested with Poiyomi Pro 10 and 11 and Poiyomi Toon 9.3. The free Poiyomi Toon 10 is planned.
  Parts on other shaders stay on your side of the portal.
- Avatars that already use Poiyomi's *Dissolve* effect for something else will clash with the portal.
- **PC only.** VRChat doesn't allow Poiyomi or avatar cameras on Android / Quest.

## About Poiyomi

This repo will never contain any Poiyomi files. The portal needs one extra line in Poiyomi's dissolve code; when you
upload, the tool will add it to a copy of your own Poiyomi shader on your PC. Your Poiyomi install itself never changes. Echo Portals is not
affiliated with Poiyomi.

## Cost

It's heavy. A second copy of your body is what comes out of the orange ring, so on the test avatar it roughly doubles
polygons, skinned meshes and material slots (VRChat rank: Very Poor). The see-through window draws the scene two more
times while it's on.

## Known limits

- One way only: in through blue, out through orange.
- People who join after you placed the rings see them in the wrong spot until you place them again. VRChat has no way
  to tell a late joiner where something was placed.
- The window is one flat picture per ring (no 3D depth in VR) and can show things that sit just behind the far ring.

## Coming next

- Going both ways.
- Throwing portals instead of placing them.
- Lighter on performance.
- An install tool for any avatar, and a test on the free Poiyomi Toon 10.

## License

[MIT](LICENSE). Uses [VRCFury](https://vrcfury.com) and works with [Poiyomi](https://www.poiyomi.com) shaders, both
by their own authors.
