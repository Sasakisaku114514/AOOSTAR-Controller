# AOOSTAR Controller · fnOS

> [!IMPORTANT]
> **fnOS is incomplete and development is on hold.** This branch preserves testing materials. There is no stable package for everyday use. Linux work now focuses on [Ubuntu on the NEX 395](https://github.com/Sasakisaku114514/AOOSTAR-Controller/tree/linux).

**English** · [简体中文](README.zh-CN.md) · [Windows branch](https://github.com/Sasakisaku114514/AOOSTAR-Controller/tree/Windows) · [Linux](https://github.com/Sasakisaku114514/AOOSTAR-Controller/tree/linux) · [Security policy](SECURITY.md)

[![fnOS build](https://github.com/Sasakisaku114514/AOOSTAR-Controller/actions/workflows/fnos.yml/badge.svg?branch=fnOS)](https://github.com/Sasakisaku114514/AOOSTAR-Controller/actions/workflows/fnos.yml?query=branch%3AfnOS)

**fnOS · x86-64 · Native application for testing**

View CPU, memory and exposed hardware sensors from the fnOS desktop. Pause the ten-second refresh, switch between English and Chinese, or export HTML and JSON. Polling stops when you close the page. The application leaves unavailable readings empty and does not control fans, power or displays.

## Before you install

- The native FPK uses a dedicated application account. The fnOS gateway handles user sessions. The dashboard and exports require administrator access.
- Build the unsigned debug package locally for a dedicated test NAS. CI simulates gateway requests and lifecycle events. Device permissions, upgrades, removal and store review are pending. GitHub does not distribute the debug package.
- For the Ubuntu or Debian desktop monitor and the latest reusable core, see the [Linux branch](https://github.com/Sasakisaku114514/AOOSTAR-Controller/tree/linux). The FPK has its own build and verification process.

## Build locally

Use a regular account on Ubuntu x86-64 with the .NET 10 SDK, Python 3, Bash, curl and util-linux.

```sh
git clone --branch fnOS --single-branch https://github.com/Sasakisaku114514/AOOSTAR-Controller.git
cd AOOSTAR-Controller
bash packaging/fnos/build.sh
(cd dist && sha256sum -c SHA256SUMS)
```

[Platform requirements and hardware checklist](docs/fnOS.md#english) · [Application](src/AOOSTAR.FnOS) · [Packaging](packaging/fnos) · [License](LICENSE)
