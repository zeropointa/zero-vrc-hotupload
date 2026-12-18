# False positive report kit

Everything a vendor form asks for, in one place. Copy-paste per vendor; nothing here
is specific to a single engine.

## File fingerprints (current build, 2026-12-18)

| File | Bytes | SHA-256 |
|---|---|---|
| `ZeroUploader.exe` | 303104 | `4A5BF7E023D106C3660ECA3E998C7ACC54ACD6EFEBCB30E8AC360BE2F3B4EDF7` |
| `tools/HotswapTool.exe` | 128000 | `F80ACEA9E922D5120AA8F4D222D6E2BD074E33BE00B5CF8F361ADC68C8F85509` |
| `tools/PreflightTool.exe` | 20480 | `910F3CE342F4D64B6248C86CCA639A6936CE21E79A622C5B4892F38FD3FCF538` |
| `tools/WorldPreflightTool.exe` | 19968 | `84902BEDE2963D9AC09CDDB54E7CA0FFBA2D2ECE59050604CE76E2A8570CC13A` |
| `tools/WorldSignTool.exe` | 6656 | `942FD8971C7372ECE3A0402847486FB2764C378F2CAAC82665950A6679C66E10` |
| `tools/VRCA-ReverseUnlocker.exe` | 2707968 | `1506822CE5A7490B40B723F8D5E2EED056E3C414B13094BC18518D7021609574` |

`VRCA-ReverseUnlocker.exe` is the separate upstream Mianchuan engine (Rust), redistributed unmodified; the other rows are built from this repository's sources.

Detection names seen on VirusTotal: `Gen.Variant.MSIL.Heracles.*`,
`IL.Trojan.MSIL.Zilla.*`, `Trojan.Win32.Wacatac.Cml`, `W64/MSIL_Tiny.AF.gen!Eldorado`,
`Generic.ml`, `Static AI - Suspicious PE`, `W32.Malware.*`.

## Where to submit

| Vendor | Entry point | Priority |
|---|---|---|
| Microsoft (Defender) | https://www.microsoft.com/en-us/wdsi/filesubmission — sign in, choose **Software developer** → "I believe this file is incorrectly detected (false positive)" | 1 — Defender is what almost every user actually runs |
| BitDefender | https://www.bitdefender.com/submit-request/ — pick **False positive**; this one submission also covers Arcabit, ALYac, eScan, G DATA, VIPRE and Emsisoft, which all license the BitDefender engine | 2 — clears most of the red rows at once |
| G DATA | https://www.gdata.de/support — "Fehlalarm / false positive" form | 3 |
| Bkav | support@bkav.com.vn (mail, attach the exe) | 4 — low impact |
| Varist | https://www.varist.com/contact/ | 5 — low impact |
| VirusTotal | open your file page → **Community** tab → vote "I don't think it's malware"; ask a few users to do the same | 6 — does not remove rows, but raises the file's reputation weight |

SentinelOne, DeepInstinct, Elastic, Palo Alto, SecureAge and Google are enterprise
engines; their rows do not affect what a player downloads. Skip them.

## Text to paste into the form

```
Subject: False positive — ZEROX VRC Hot Upload (open source, AGPL-3.0)

The file is a signed-free .NET Framework 4.8 assembly built with the Windows
csc.exe compiler from the source published with the same release.

SHA-256: <fill in the hash of the exact file you uploaded>

What it is: a desktop uploader for VRChat that talks to the official public API
(api.vrchat.cloud) to upload avatar (.vrca) and world (.vrcw) content. Source:
https://github.com/zeropointa/zero-vrc-hotupload (AGPL-3.0, C# + a small C++ helper).

Why the heuristic fires: the assembly is unsigned, has a brand new hash, P/Invokes
LoadLibrary/GetProcAddress to verify its own native DLL exports, starts sibling
executables from its own folder (HotswapTool.exe, xz.exe, and the optional unlock engine), stores the user's own
session token with DPAPI, and uploads over HTTPS.

What it does not do: no registry Run key, no startup folder entry, no scheduled
task, no keyboard hooks, no WriteProcessMemory/CreateRemoteThread, no runtime
download of a second payload. The only remote host is api.vrchat.cloud.

Detection name reported: <fill in>.

Please reclassify. Happy to provide the build script or a reproducible build on
request.
```

## After submitting

- Microsoft usually answers in 24–72 h; BitDefender in 1–3 days.
- Re-scan on VirusTotal after they reply — rows disappear within hours of the
  signature update.
- A new build gets a new hash and can be re-flagged. Re-check VT after every
  release, and keep this file next to the release so the next report takes two
  minutes.
