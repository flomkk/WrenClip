# Security policy

## Reporting a vulnerability

**Please don't open a public issue.** Otherwise everybody knows about the vulnerability before there is a fix.

Report it privately instead: [**Report a vulnerability**](../../security/advisories/new), also reachable through the
**Security** tab of this repository. Only you and the maintainer can see the report.

It helps if you include:

- what an attacker can do with it, and what they need for that
- the steps to reproduce it, or a small example
- the version of WrenClip (at the bottom left of the settings) and of Windows

Please leave out other people's data, passwords and API keys.

## What happens next

1. You get an answer in the report as soon as it has been read. WrenClip is a spare-time project by one person, so this can
   take a few days.
2. If the vulnerability is confirmed, it is fixed in a new version, and the release notes say that it is a security update.
3. After that the vulnerability is published, and you are named if you want to be.

Please keep the details to yourself until the fixed version is out. There is no reward program.

## Supported versions

Only the newest version gets security fixes.

| Version | Supported |
|---|---|
| newest version | yes |
| all older versions | no, please update |

## What counts

Especially interesting are vulnerabilities in:

- the updater and installer, for example a way around the signature check
- the optional sensor service for the CPU temperature, which runs with elevated rights
- the storage of credentials for YouTube and your own upload servers
- opening clips, pictures, settings files or uploader files from somebody else

Vulnerabilities in FFmpeg, PawnIO and other bundled components are best reported to those projects directly. If WrenClip
ships an affected version, a report here is welcome too.

These don't count: virus scanner false alarms, the missing code signature of the program files, and attacks that require
the attacker to already control your Windows account.
