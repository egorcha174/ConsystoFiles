# SevenZipSharp 1.0.4 (Consysto)

`src/Files.App/Assets/Libraries/SevenZipSharp.1.0.4.nupkg` is built from
[files-community/SevenZipSharp](https://github.com/files-community/SevenZipSharp) at commit
`9725bda53e1ee018b39a51c268a90c4905915926` (the same commit as the upstream 1.0.3 package)
with `unpackaged-load.patch` applied. The library is licensed under LGPL-3.0.

Why: the upstream Release build loads `7z64.dll` with `LoadPackagedLibrary`, which works only
in a packaged (MSIX) process. Consysto Files is installed with NSIS or run as a portable copy,
so archive creation and extraction failed with `APPMODEL_ERROR_NO_PACKAGE` (15700).
The patch keeps `LoadPackagedLibrary` and, when the process has no package, loads the library
from the application folder with `LoadLibraryExW`.

Rebuild:

```
git clone https://github.com/files-community/SevenZipSharp
cd SevenZipSharp
git checkout 9725bda53e1ee018b39a51c268a90c4905915926
git apply <path>/unpackaged-load.patch
dotnet build SevenZip/SevenZip.csproj -c Release -p:Version=1.0.4
dotnet pack SevenZip/SevenZip.csproj -c Release -p:Version=1.0.4 --no-build -o out
```
