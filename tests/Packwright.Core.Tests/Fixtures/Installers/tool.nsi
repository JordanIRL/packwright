Unicode true
Name "Fabrikam Notes"
OutFile "FabrikamNotes-5.2.0-setup.exe"
InstallDir "$PROGRAMFILES64\Fabrikam Notes"
RequestExecutionLevel admin
VIProductVersion "5.2.0.0"
VIAddVersionKey "ProductName" "Fabrikam Notes"
VIAddVersionKey "CompanyName" "Fabrikam, Inc."
VIAddVersionKey "FileDescription" "Fabrikam Notes Setup"
VIAddVersionKey "FileVersion" "5.2.0.0"
VIAddVersionKey "ProductVersion" "5.2.0"
VIAddVersionKey "LegalCopyright" "(c) Fabrikam"
Section "Main"
  SetOutPath "$INSTDIR"
  File "agent.txt"
  WriteUninstaller "$INSTDIR\uninstall.exe"
SectionEnd
Section "Uninstall"
  Delete "$INSTDIR\agent.txt"
  Delete "$INSTDIR\uninstall.exe"
  RMDir "$INSTDIR"
SectionEnd
