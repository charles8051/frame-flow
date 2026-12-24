# License of the FrameFlow.Inference.Dml package

This package holds two works under two licenses.

| Files | License |
|---|---|
| Everything except `DirectML.dll` | GNU Affero General Public License, version 3 only (`LICENSE.md`), with the additional permission in `LICENSE-EXCEPTION.md` |
| `runtimes/win-x64/native/DirectML.dll` | Microsoft Software License Terms, Microsoft DirectX Machine Learning (`LICENSE-DirectML.txt`), with third-party notices in `ThirdPartyNotices-DirectML.txt` |

`DirectML.dll` is an unmodified file from Microsoft's `Microsoft.AI.DirectML` package. It is not under the AGPL. Its
license allows distribution in applications that run on Windows and Xbox, and you must comply with it yourself.
`LICENSE-EXCEPTION.md` lets you combine it with this package.
