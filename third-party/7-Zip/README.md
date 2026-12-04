# 7-Zip (7za.exe and 7z.sfx)

Arca uses 7-Zip's standalone command-line program to read Microsoft Cabinet (`.cab`) archives and to create `.7z` archives and password-protected (AES-256) archives. CAB reading uses 7-Zip's stored, MSZIP, Quantum and LZX decoders, including linked cabinet sets when the required volumes are available.

- File: `7za.exe`, the 64-bit (`x64/`) copy from the official **7-Zip Extra 26.05** package by Igor Pavlov,
  `7z2605-extra.7z` from <https://github.com/ip7z/7zip/releases/tag/26.05>.
- SHA-256 of `7z2605-extra.7z`: `f27a8f103c84785026edcba1f67faf1357225df9d19ddb0b7760d55947141bc7`
- SHA-256 of `7za.exe`: `7ddf0a3bc451e166679296be630d6f0573eb386159c04184761c43020c484291`
- Licence: GNU LGPL, with parts under the BSD 3-clause and 2-clause licences; see `License.txt`, which ships next to
  `7za.exe` in every Arca release as that licence requires. The package contains no unRAR code.
- `License.txt` allows signing the exe with a third party's certificate, so the release signs it with Arca's.

To update: download the newer `7z<ver>-extra.7z` from the same releases page, replace `7za.exe` with its `x64/7za.exe`
and `License.txt` with its `License.txt`, and update the version and both hashes above.

## 7z.sfx (self-extracting archives)

`7z.sfx` is 7-Zip's extractor program: Arca puts it in front of a 7z archive to make a self-extracting `.exe`, which
asks where to unpack and needs no archive app. It is not in the 7-Zip Extra package, and it isn't kept in git:
`tools/Get-7ZipSfx.ps1` takes it from the official installer `7z2605-x64.exe` (same release page), accepting only the
installer whose SHA-256 is `fd99e86f57d8f429ef5ed045bf98315af962e2309b0f1ba87a147a44c71647d0`. The build and release
run that script; without the file Arca still works and says it can't make self-extracting archives. It is covered by
the same `License.txt` (GNU LGPL) and contains no unRAR code. It is left unsigned, because an archive appended after
a signature would break it. To update, change the URL and hash in the script together with `7za.exe`.
