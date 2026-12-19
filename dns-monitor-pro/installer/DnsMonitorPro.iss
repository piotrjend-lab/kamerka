; DNS Monitor Pro — instalator aplikacji desktopowej i usługi odbiornika (komputer administratora, Windows 10/11).
; Kompilacja: iscc /DAppVersion=1.0.0 /DPublishDir=..\publish installer\DnsMonitorPro.iss
; Oczekuje katalogów: {#PublishDir}\Desktop oraz {#PublishDir}\Receiver (dotnet publish, self-contained win-x64).
#ifndef AppVersion
  #define AppVersion "1.0.0"
#endif
#ifndef PublishDir
  #define PublishDir "..\publish"
#endif
#define ServiceName "DnsMonitorReceiver"
#define RuleName "DNS Monitor Pro - odbiornik"
#define Operators "DnsMonitorPro-Operatorzy"

[Setup]
AppId={{6E0B3C4B-7C0E-4E55-9A51-0D5A6F3B7A11}
AppName=DNS Monitor Pro
AppVersion={#AppVersion}
AppPublisher=DNS Monitor Pro
DefaultDirName={autopf}\DNS Monitor Pro
DefaultGroupName=DNS Monitor Pro
DisableProgramGroupPage=yes
PrivilegesRequired=admin
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.17763
OutputBaseFilename=DnsMonitorPro-Setup-{#AppVersion}
OutputDir=..\dist
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
UninstallDisplayName=DNS Monitor Pro
CloseApplications=yes
SetupLogging=yes

[Languages]
Name: "pl"; MessagesFile: "compiler:Languages\Polish.isl"

[Files]
Source: "{#PublishDir}\Desktop\*"; DestDir: "{app}\Desktop"; Flags: recursesubdirs ignoreversion
Source: "{#PublishDir}\Receiver\*"; DestDir: "{app}\Receiver"; Flags: recursesubdirs ignoreversion

[Icons]
Name: "{group}\DNS Monitor Pro"; Filename: "{app}\Desktop\DnsMonitorPro.exe"
Name: "{autodesktop}\DNS Monitor Pro"; Filename: "{app}\Desktop\DnsMonitorPro.exe"; Tasks: desktopicon

[Tasks]
Name: "desktopicon"; Description: "Utwórz skrót na pulpicie"
Name: "firewall"; Description: "Dodaj regułę Zapory Windows dla portu odbiornika (tylko wskazany serwer DNS, tylko profile Domena/Prywatny)"

[Run]
Filename: "{app}\Desktop\DnsMonitorPro.exe"; Description: "Uruchom DNS Monitor Pro"; Flags: postinstall nowait skipifsilent runasoriginaluser

[Code]
var
  DataPage: TInputDirWizardPage;
  NetPage: TInputQueryWizardPage;
  AccessPage: TInputQueryWizardPage;
  IsUpgrade: Boolean;

function Root(): String;
begin
  Result := ExpandConstant('{commonappdata}\DnsMonitorPro');
end;

function ReceiverExe(): String;
begin
  Result := ExpandConstant('{app}\Receiver\DnsMonitor.Receiver.exe');
end;

function RunLogged(const FileName, Params: String): Integer;
var
  Code: Integer;
begin
  if not Exec(FileName, Params, '', SW_HIDE, ewWaitUntilTerminated, Code) then Code := -1;
  Log(Format('%s %s -> %d', [FileName, Params, Code]));
  Result := Code;
end;

function Sc(const Params: String): Integer;
begin
  Result := RunLogged(ExpandConstant('{sys}\sc.exe'), Params);
end;

function ServiceExists(): Boolean;
begin
  Result := Sc('query {#ServiceName}') = 0;
end;

procedure StopService();
var
  I: Integer;
begin
  if not ServiceExists() then Exit;
  Sc('stop {#ServiceName}');
  // Czekamy na zwolnienie plików (usługa domyka bazę SQLite).
  for I := 1 to 60 do
  begin
    if RunLogged(ExpandConstant('{cmd}'), '/C sc query {#ServiceName} | find "STOPPED"') = 0 then Exit;
    Sleep(500);
  end;
end;

procedure InitializeWizard();
begin
  IsUpgrade := FileExists(Root() + '\Receiver\receiver.json');

  DataPage := CreateInputDirPage(wpSelectDir, 'Lokalizacja bazy danych',
    'Gdzie przechowywać historię zapytań DNS (do 180 dni)?',
    'Baza SQLite może osiągnąć rozmiar kilkudziesięciu GB. Wskaż lokalny dysk z wolnym miejscem (nie udział sieciowy).' + #13#10 +
    'Przy aktualizacji istniejąca baza i ustawienia pozostają bez zmian.', False, '');
  DataPage.Add('Katalog bazy danych:');
  DataPage.Values[0] := GetPreviousData('DataDir', Root() + '\Receiver\data');

  NetPage := CreateInputQueryPage(DataPage.ID, 'Komunikacja z kolektorem',
    'Port odbiornika i adres serwera DNS',
    'Kolektor na serwerze DNS łączy się z tym komputerem po TLS z wzajemnym uwierzytelnianiem certyfikatami. ' +
    'Port nie musi i nie powinien być dostępny z internetu.');
  NetPage.Add('Port TCP odbiornika (1024–65535):', False);
  NetPage.Add('Adres IP serwera DNS / kontrolera domeny (do reguły zapory; puste = cała podsieć lokalna):', False);
  NetPage.Values[0] := GetPreviousData('Port', '47853');
  NetPage.Values[1] := GetPreviousData('DcIp', '');

  AccessPage := CreateInputQueryPage(NetPage.ID, 'Dostęp do danych',
    'Kto oprócz administratorów może przeglądać dane?',
    'Baza danych jest dostępna wyłącznie dla administratorów tego komputera oraz członków lokalnej grupy „{#Operators}”. ' +
    'Podaj konto, które ma zostać dodane do tej grupy (np. FIRMA\jan.kowalski), albo pozostaw puste. ' +
    'Zmiana członkostwa działa po ponownym zalogowaniu użytkownika.');
  AccessPage.Add('Konto operatora (opcjonalnie):', False);
  AccessPage.Values[0] := GetPreviousData('Operator', GetEnv('USERDOMAIN') + '\' + GetUserNameString());
end;

function ShouldSkipPage(PageID: Integer): Boolean;
begin
  // Przy aktualizacji nie zmieniamy lokalizacji bazy ani portu — robi się to w ustawieniach aplikacji.
  Result := IsUpgrade and ((PageID = DataPage.ID) or (PageID = NetPage.ID));
end;

function NextButtonClick(CurPageID: Integer): Boolean;
var
  Port: Integer;
begin
  Result := True;
  if CurPageID = NetPage.ID then
  begin
    Port := StrToIntDef(NetPage.Values[0], 0);
    if (Port < 1024) or (Port > 65535) then
    begin
      MsgBox('Port musi być liczbą z zakresu 1024–65535.', mbError, MB_OK);
      Result := False;
    end;
  end;
end;

procedure RegisterPreviousData(PreviousDataKey: Integer);
begin
  SetPreviousData(PreviousDataKey, 'DataDir', DataPage.Values[0]);
  SetPreviousData(PreviousDataKey, 'Port', NetPage.Values[0]);
  SetPreviousData(PreviousDataKey, 'DcIp', NetPage.Values[1]);
  SetPreviousData(PreviousDataKey, 'Operator', AccessPage.Values[0]);
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  Stamp, Old: String;
begin
  Result := '';
  if IsUpgrade then
  begin
    // Kopia konfiguracji przed aktualizacją (ustawienia, lista kolektorów, certyfikaty zaszyfrowane DPAPI).
    Old := ReceiverExe();
    if FileExists(Old) then
    begin
      Stamp := GetDateTimeString('yyyymmdd-hhnnss', #0, #0);
      ForceDirectories(Root() + '\config-backups');
      RunLogged(Old, 'export-config "' + Root() + '\config-backups\config-' + Stamp + '.zip"');
    end;
  end;
  StopService();
end;

procedure Icacls(const Params: String);
begin
  RunLogged(ExpandConstant('{sys}\icacls.exe'), Params);
end;

procedure ConfigureService();
var
  DataDir, Port, DcIp, Remote, Op, Args: String;
  Code: Integer;
begin
  DataDir := RemoveBackslash(DataPage.Values[0]);
  Port := NetPage.Values[0];
  DcIp := Trim(NetPage.Values[1]);
  Op := Trim(AccessPage.Values[0]);

  ForceDirectories(Root() + '\Receiver');
  if not IsUpgrade then
  begin
    Args := 'init --port ' + Port;
    if CompareText(DataDir, Root() + '\Receiver\data') <> 0 then Args := Args + ' --data "' + DataDir + '"';
    Code := RunLogged(ReceiverExe(), Args);
    if Code <> 0 then
      MsgBox('Inicjalizacja odbiornika nie powiodła się (kod ' + IntToStr(Code) + '). Szczegóły: ' + Root() + '\Receiver\logs.', mbError, MB_OK);
  end
  else
  begin
    // Port i katalog bazy z istniejącej konfiguracji pozostają bez zmian; init uzupełnia tylko brakujące elementy.
    RunLogged(ReceiverExe(), 'init');
  end;

  // Usługa działa na koncie wirtualnym NT SERVICE\DnsMonitorReceiver — bez hasła i bez uprawnień administratora.
  if not ServiceExists() then
    Sc('create {#ServiceName} binPath= "\"' + ReceiverExe() + '\"" start= delayed-auto obj= "NT SERVICE\{#ServiceName}" DisplayName= "DNS Monitor Pro - odbiornik"')
  else
    Sc('config {#ServiceName} binPath= "\"' + ReceiverExe() + '\"" start= delayed-auto obj= "NT SERVICE\{#ServiceName}"');
  Sc('description {#ServiceName} "Odbiera zdarzenia DNS z kolektora, zapisuje je w lokalnej bazie SQLite i analizuje. Działa także przy zamkniętej aplikacji."');
  Sc('sidtype {#ServiceName} unrestricted');
  Sc('failure {#ServiceName} reset= 86400 actions= restart/5000/restart/30000/restart/300000');
  Sc('failureflag {#ServiceName} 1');

  // Grupa operatorów (odczyt danych bez uprawnień administratora).
  RunLogged(ExpandConstant('{sys}\net.exe'), 'localgroup "{#Operators}" /add /comment:"Odczyt danych DNS Monitor Pro"');
  if Op <> '' then RunLogged(ExpandConstant('{sys}\net.exe'), 'localgroup "{#Operators}" "' + Op + '" /add');

  // Uprawnienia: konfiguracja i klucze — tylko SYSTEM, Administratorzy i konto usługi. Baza — dodatkowo odczyt dla operatorów.
  Icacls('"' + Root() + '\Receiver" /inheritance:r /grant:r "*S-1-5-18:(OI)(CI)F" "*S-1-5-32-544:(OI)(CI)F" "NT SERVICE\{#ServiceName}:(OI)(CI)M"');
  Icacls('"' + Root() + '\Receiver" /grant "{#Operators}:(RX)"');
  if IsUpgrade then
    Exit; // katalog bazy ma już uprawnienia; usługę uruchamia wywołujący
  ForceDirectories(DataDir);
  Icacls('"' + DataDir + '" /inheritance:r /grant:r "*S-1-5-18:(OI)(CI)F" "*S-1-5-32-544:(OI)(CI)F" "NT SERVICE\{#ServiceName}:(OI)(CI)M" "{#Operators}:(OI)(CI)RX"');

  if WizardIsTaskSelected('firewall') then
  begin
    if DcIp = '' then Remote := 'LocalSubnet' else Remote := DcIp;
    RunLogged(ExpandConstant('{sys}\netsh.exe'), 'advfirewall firewall delete rule name="{#RuleName}"');
    RunLogged(ExpandConstant('{sys}\netsh.exe'), 'advfirewall firewall add rule name="{#RuleName}" dir=in action=allow protocol=TCP localport=' + Port +
      ' remoteip=' + Remote + ' profile=domain,private program="' + ReceiverExe() + '"');
  end;
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if CurStep = ssPostInstall then
  begin
    ConfigureService();
    if Sc('start {#ServiceName}') <> 0 then
      MsgBox('Nie udało się uruchomić usługi odbiornika. Sprawdź dziennik: ' + Root() + '\Receiver\logs.', mbError, MB_OK);
  end;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if CurUninstallStep = usUninstall then
  begin
    StopService();
    Sc('delete {#ServiceName}');
    RunLogged(ExpandConstant('{sys}\netsh.exe'), 'advfirewall firewall delete rule name="{#RuleName}"');
  end;
  if CurUninstallStep = usPostUninstall then
  begin
    // Dane są zachowywane domyślnie. Usuwamy je wyłącznie po wyraźnym potwierdzeniu (nigdy w trybie cichym).
    if not UninstallSilent() then
      if MsgBox('Czy usunąć także zebrane dane DNS, ustawienia i klucze z katalogu ' + Root() + '\Receiver?' + #13#10 +
                'Baza w niestandardowej lokalizacji nie jest usuwana automatycznie. Tej operacji nie można cofnąć.',
                mbConfirmation, MB_YESNO or MB_DEFBUTTON2) = IDYES then
      begin
        DelTree(Root() + '\Receiver', True, True, True);
        RunLogged(ExpandConstant('{sys}\net.exe'), 'localgroup "{#Operators}" /delete');
      end;
  end;
end;
