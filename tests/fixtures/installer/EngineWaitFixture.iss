[Setup]
AppId=U77EngineWaitFixture
AppName=U77 Engine Wait Fixture
AppPublisher=Uninstaller 77 Test Lab
AppVersion=1.0.0
DefaultDirName={localappdata}\U77EngineWaitFixture
PrivilegesRequired=lowest
DisableProgramGroupPage=yes
Uninstallable=yes
UninstallDisplayName=U77 Engine Wait Fixture
OutputBaseFilename=U77-EXE-Fixture

[Files]
Source: "{#FixtureMarker}"; DestDir: "{app}"; DestName: "u77-owned-marker.txt"

[Code]
function InitializeUninstall: Boolean;
begin
  if FileExists(ExpandConstant('{app}\hang.flag')) then begin
    Sleep(14000);
    Result := False;
  end else
    Result := not FileExists(ExpandConstant('{app}\failure.flag'));
end;
