# LanBridge

[简体中文](README.md) · English

LanBridge transfers files directly between two Windows PCs on the same local network. No cloud storage or account is required. It supports 64-bit Windows 10 and 11 on a trusted private IPv4 network.

**[Download the Windows x64 ZIP](https://github.com/Deztal-Lite/LanBridge/releases/latest)**, extract it, and open `dist\LanBridge.exe`. The release includes the .NET runtime.

## Transfer files in three steps

1. **Open LanBridge on both PCs.** Connect both to the same trusted Wi-Fi or wired network. LanBridge starts in host mode. On the PC that holds the files, open **Settings**, turn on **Run as agent**, and save.
2. **Pair the PCs.** On the agent, choose **Show code** and leave the window open. On the host, select the agent and choose **Pair**. Verify that the fingerprints match, then enter the agent's six-digit code.
3. **Share and download.** On the agent, open **My shares** and add a folder. On the host, select the share and double-click a file to download it. Shares are read-only by default. To upload from the host, switch that share to read/write on the agent.

Closing the window minimizes LanBridge to the system tray. To exit completely, right-click its tray icon and select **Quit**.

## Change the interface language

LanBridge supports Simplified Chinese, Traditional Chinese, English, and Japanese. On first launch it follows the Windows display language and falls back to English. To change it, pick a language in the first row of **Settings**, save, select **Quit** in the tray, then reopen LanBridge. Each PC can use a different language. An upgrade keeps existing pairings and shares.

Windows dialogs and system errors may still use your Windows language. Some older transfer logs may retain their original language.

## Can't find the other PC?

- Check that both PCs are on the same trusted network and that Windows marks it as **Private**.
- On the host, choose **Scan network** or enter the agent's IPv4 address manually.
- If Windows Firewall blocks the connection, run the included `firewall.ps1` in an administrator PowerShell window on both PCs. It limits access to the specified subnet on private networks. The default is `192.168.31.0/24`; use `-Subnet` for your actual subnet, and `-Exe` if the executable isn't in `dist`. Don't forward ports on your router.

Default ports: UDP 39100 for discovery, TCP 39100 for control, and TCP 39101 for file transfer.

## Build from source

Install the .NET 9 SDK on Windows, then run this in the repository root:

~~~powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\build.ps1
~~~

Open `dist\LanBridge.exe`. The first build may download runtime components. See the [test checklist (Chinese)](验收清单.md) for the self-test command and two-PC acceptance checks. To edit translations, update [Languages.json](src/LanBridge/Languages.json) and preserve placeholders such as `{0}` and line breaks.

## Good to know

- Share only the folders you intend to expose. Connections use TLS after pairing, and the agent controls share permissions.
- You can pause, resume, or cancel an active transfer. After a disconnect or app exit, restart that transfer.
- Remote power controls are off by default. Leave them off unless you need them.

[MIT license](LICENSE) · [.NET and third-party notices](notices/)
