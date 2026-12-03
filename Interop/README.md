# SAP interop assemblies

Put the SAP interop DLLs here, one folder per SAP version and platform:

```
Interop/
  10/
    x64/  SAPbobsCOM.dll  SAPbouiCOM.dll
    x86/  SAPbobsCOM.dll  SAPbouiCOM.dll
  9.3/
    x86/  ...
```

Only projects with `<UseSapInterop>true</UseSapInterop>` reference them. The version and platform come from
the solution configuration (for example `Release-SAP10-x64`) or from the command line:
`dotnet build -p:SapVersion=10 -p:SapPlatform=x64`. The compile constant is `SAP_V10`, `SAP_V9_3` and so on.
