# Windows RDP interop

Use a Windows x64 machine with the RDP ActiveX control, PowerShell and the .NET Framework SDK tools. Run `./windows/lib/BuildAxMSTSCLib.ps1` from the repository root. Pass `-AximpPath` for a nonstandard SDK installation.

The script generates `AxMSTSCLib.dll` and `MSTSCLib.dll` beside this file, where the desktop project expects them. Both files are local build inputs excluded from source control. The Windows workflow generates its own copies on each hosted runner.
