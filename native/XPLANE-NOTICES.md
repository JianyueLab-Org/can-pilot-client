# X-Plane native traffic plugin

The unified CAN Pilot client ships the `XPC_for_CAN` native X-Plane plugin. Its source is in this repository:

- Source: `native/xplane-plugin` (moved from the archived https://github.com/JianyueLab-Org/can-xplane-client,
  `native_plugin/` at `815c842c792f6bbb3eea23457c472dc2aaa27f41`)
- Binary: `native/XPC_for_CAN-plugin.zip`, built from `native/xplane-plugin` of the same commit
- Protocol: local UDP, 127.0.0.1:49900 by default, JSON/base64 v3. If 49900 cannot be bound, the plugin
  falls back to another port and writes it to `XPC_for_CAN/port.txt`, which the client reads.

Build instructions: `native/xplane-plugin/README.md`, section 4.

The plugin includes these third-party components, with their original notices retained in source:

- `native/xplane-plugin/src`: adapted from swift xswiftbus, GPL-3.0-or-later.
  Copyright (C) 2013 swift Project Community / Contributors; Copyright (C) 2026 XPC for CAN contributors.
- `native/xplane-plugin/xplanemp2`: swift-project/xplanemp2, MIT.
- `native/xplane-plugin/third_party/nlohmann`: nlohmann/json, MIT.

Plugin installation and CSL rendering remain in the separate X-Plane process. The desktop client uses its shared C# FSD and voice implementations and does not include the Python voice worker.

To rebuild the plugin and the archive, run `python tools/package-xplane-plugin.py --sdk <X-Plane SDK>`. This is a build-time helper; Python is not needed to run the client.
