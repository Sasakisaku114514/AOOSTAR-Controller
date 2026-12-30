# AOOSTAR Controller · GEAK OS

> [!IMPORTANT]
> **GEAK OS is incomplete and development is on hold.** This branch preserves testing materials. There is no stable package for everyday use. Linux work now focuses on [Ubuntu on the NEX 395](https://github.com/Sasakisaku114514/AOOSTAR-Controller/tree/linux).

**English** · [简体中文](README.zh-CN.md) · [Windows branch](https://github.com/Sasakisaku114514/AOOSTAR-Controller/tree/Windows) · [Linux](https://github.com/Sasakisaku114514/AOOSTAR-Controller/tree/linux) · [Security policy](SECURITY.md)

**GEAK OS · x86-64 · Host compatibility testing**

This branch tracks GEAK OS integration. Use the read-only [Linux monitor](https://github.com/Sasakisaku114514/AOOSTAR-Controller/tree/linux) to check what the host exposes. Device testing, native packaging, authentication and lifecycle integration are pending.

## Take a first reading

1. Run `uname -m`, `uname -r` and `ldd --version` on the host as a regular user. Check the architecture, kernel and C library. Containers may show different CPU, memory and sensor readings.
2. Sign in to GitHub and download `aoostar-linux-preview` from a successful [Linux build](https://github.com/Sasakisaku114514/AOOSTAR-Controller/actions/workflows/linux.yml?query=branch%3Alinux). Extract the entire ZIP. On x86-64 hosts using glibc, run the following in the extracted folder. No system package installation is required.

```sh
sha256sum -c SHA256SUMS
tar -xzf aoostar-*-linux-x64.tar.gz
cd aoostar-linux-x64
./aoostar-linux --json > snapshot.json
./aoostar-linux --html > report.html
```

Open the local report in a browser and compare CPU, available memory and sensors with the NAS status page. Record the GEAK OS version separately. The monitor may show Debian as the distribution. Review reports before sharing, then remove the extracted directory and saved files after testing. The monitor does not listen on a port or write to hardware.

[Host validation guide](docs/geakOS.md#host-validation) · [Separate fnOS branch](https://github.com/Sasakisaku114514/AOOSTAR-Controller/tree/fnOS) · [License](LICENSE)
