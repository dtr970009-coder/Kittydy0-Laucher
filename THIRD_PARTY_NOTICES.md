# Third-party notices

The Microsoft account path downloads the official Windows portable ZIP from the Sunrise Launcher GitHub release, verifies its SHA-256 against that release's `SHA256SUMS`, and extracts the unchanged files under the user's KittyDy0 data folder.

The Offline Rust path includes `sunrise-cli.exe`, compiled from the MIT-licensed source in `games1773/sunrise-launcher` at commit `b74d4912a645768403a12611b808f24fd5e5aa1a`. KittyDy0 applies `tools/patch-horizon-mirror.ps1` during the build to add a signed-checksum-verified mirror fallback for Horizon build downloads.

Upstream source: https://github.com/games1773/sunrise-launcher/tree/b74d4912a645768403a12611b808f24fd5e5aa1a

The upstream `Cargo.toml` declares the MIT license. The following notice is included with the launcher:

Copyright (c) games1773

Permission is hereby granted, free of charge, to any person obtaining a copy of this software and associated documentation files (the "Software"), to deal in the Software without restriction, including without limitation the rights to use, copy, modify, merge, publish, distribute, sublicense, and/or sell copies of the Software, and to permit persons to whom the Software is furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY, FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM, OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE SOFTWARE.

Required Notice: Copyright The Sunrise contributors (https://github.com/sunrise-org/sunrise-launcher)

Required Notice: Copyright The Sunrise contributors (https://github.com/sunrise-org/sunrise)

Licensor Line of Business: Sunrise, a Minecraft-compatible game client, server and launcher (https://github.com/sunrise-org/sunrise)

## Upstream projects

- Sunrise Launcher source: https://github.com/sunrise-org/sunrise-launcher
- Sunrise Launcher license (PolyForm Shield 1.0.0): https://github.com/sunrise-org/sunrise-launcher/blob/main/LICENSE
- Sunrise game source: https://github.com/sunrise-org/sunrise
- Sunrise game license and Sunrise Additional Terms: https://github.com/sunrise-org/sunrise/blob/main/LICENSE
- Official portable install instructions: https://playsunrise.net/docs/install

The Sunrise Launcher and game remain separate upstream components. KittyDy0's Sunrise integration is unofficial and is not affiliated with, endorsed by, or sponsored by the Sunrise contributors, Mojang, or Microsoft. Their names and marks belong to their respective owners.

Please read the upstream license terms before redistributing or modifying either project. The notices above are attribution information, not legal advice or a grant of rights.
