; DNS Monitor Pro — instalator kolektora (Windows Server z rolą DNS Server, np. kontroler domeny).
; Kompilacja: iscc /DAppVersion=1.0.0 /DPublishDir=..\publish installer\DnsMonitorCollector.iss
;
; Instalator NIE zmienia konfiguracji serwera DNS, NIE włącza dziennika analitycznego, NIE instaluje bazy danych
; ani środowiska .NET w systemie (pliki wykonawcze są samowystarczalne) i NIE otwiera portów przychodzących.
; Wymaga wyraźnego zatwierdzenia przez administratora — także w trybie cichym (/APPROVE=1).
#ifndef AppVersion
  #define AppVersion "1.0.0"
#endif
#ifndef PublishDir
  #define PublishDir "..\publish"
#endif
#define ServiceName "DnsMonitorCollector"

[Setup]
AppId={{B3F7A0A2-21C4-4E2B-8C0D-5E6D1F0A9C22}
AppName=DNS Monitor Pro - kolektor DNS
AppVersion={#AppVersion}
AppPublisher=DNS Monitor Pro
DefaultDirName={autopf}\DNS Monitor Pro Collector
DisableProgramGroupPage=yes
PrivilegesRequired=admin
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.14393
OutputBaseFilename=DnsMonitorCollector-Setup-{#AppVersion}
OutputDir=..\dist
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
SetupLogging=yes
Uninstallable=yes

[Languages]
Name: "pl"; MessagesFile: "compiler:Languages\Polish.isl"

[Files]
Source: "{#PublishDir}\Collector\*"; DestDir: "{app}"; Flags: recursesubdirs ignoreversion

[Code]
var
  ApprovePage: TInputOptionWizardPage;
  PairPage: TInputFileWizardPage;
  PassPage: TInputQueryWizardPage;
  AccountPage: TInputOptionWizardPage;
  AlreadyPaired: Boolean;

function Root(): String;
begin
  Result := ExpandConstant('{commonappdata}\DnsMonitorPro\Collector');
end;

function CollectorExe(): String;
begin
  Result := ExpandConstant('{app}\DnsMonitor.Collector.exe');
end;

function RunLogged(const FileName, Params: String): Integer;
var
  Code: Integer;
begin
  if not Exec(FileName, Params, '', SW_HIDE, ewWaitUntilTerminated, Code) then Code := -1;
  // Parametry mogą wskazywać plik z hasłem, ale samo hasło nigdy nie trafia do wiersza poleceń ani do dziennika.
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
  for I := 1 to 60 do
  begin
    if RunLogged(ExpandConstant('{cmd}'), '/C sc query {#ServiceName} | find "STOPPED"') = 0 then Exit;
    Sleep(500);
  end;
end;

function InitializeSetup(): Boolean;
begin
  Result := True;
  // Tryb cichy wymaga jawnego zatwierdzenia w wierszu poleceń — nigdy nie instalujemy „przy okazji”.
  if WizardSilent() and (ExpandConstant('{param:APPROVE|0}') <> '1') then
  begin
    Log('Instalacja cicha bez /APPROVE=1 — przerwano.');
    Result := False;
    Exit;
  end;
  if Sc('query DNS') <> 0 then
    if not WizardSilent() then
      if MsgBox('Na tym komputerze nie wykryto usługi Microsoft DNS Server. Kolektor ma sens tylko na serwerze DNS.' + #13#10 +
                'Kontynuować mimo to?', mbConfirmation, MB_YESNO or MB_DEFBUTTON2) <> IDYES then
        Result := False;
end;

procedure InitializeWizard();
begin
  AlreadyPaired := FileExists(Root() + '\identity.json') and FileExists(Root() + '\client.pfx.sec');

  ApprovePage := CreateInputOptionPage(wpWelcome, 'Zatwierdzenie administratora',
    'Instalacja na serwerze DNS / kontrolerze domeny',
    'Instalator doda na tym serwerze jedną lekką usługę Windows „DNS Monitor Pro - kolektor DNS”, która:' + #13#10 +
    '  • odczytuje zdarzenia zapytań DNS przez własną sesję ETW (tylko odczyt),' + #13#10 +
    '  • buforuje je na dysku i wysyła szyfrowanym kanałem (TLS, certyfikaty) do komputera z aplikacją,' + #13#10 +
    '  • działa na koncie o ograniczonych uprawnieniach (LocalService), bez uprawnień Domain Admin.' + #13#10 + #13#10 +
    'Instalator NIE zmienia konfiguracji DNS, NIE instaluje bazy danych i NIE otwiera portów przychodzących.',
    False, False);
  ApprovePage.Add('Jestem administratorem tego serwera i zatwierdzam instalację kolektora');
  // W trybie cichym zatwierdzeniem jest jawny parametr /APPROVE=1 (sprawdzony w InitializeSetup).
  ApprovePage.Values[0] := WizardSilent() and (ExpandConstant('{param:APPROVE|0}') = '1');

  PairPage := CreateInputFilePage(ApprovePage.ID, 'Parowanie z aplikacją',
    'Wskaż plik parowania wygenerowany w DNS Monitor Pro',
    'Plik *.dnsmpair tworzy się w aplikacji: Ustawienia → Kolektory → „Sparuj nowy kolektor”. ' +
    'Zawiera adres odbiornika, certyfikat urzędu oraz zaszyfrowany klucz tego kolektora.');
  PairPage.Add('Plik parowania:', 'Plik parowania DNS Monitor Pro (*.dnsmpair)|*.dnsmpair', '.dnsmpair');
  PairPage.Values[0] := ExpandConstant('{param:PAIRING|}');

  PassPage := CreateInputQueryPage(PairPage.ID, 'Hasło parowania',
    'Podaj jednorazowe hasło parowania',
    'Hasło zostało wyświetlone w aplikacji podczas tworzenia pliku parowania. Nie jest nigdzie zapisywane.');
  PassPage.Add('Hasło parowania:', True);

  AccountPage := CreateInputOptionPage(PassPage.ID, 'Konto usługi',
    'Na jakim koncie ma działać kolektor?',
    'Zalecane jest konto LocalService: brak dostępu do sieci jako konto komputera, brak uprawnień administratora. ' +
    'Jeżeli po instalacji dziennik kolektora zgłosi odmowę dostępu do ETW, zainstaluj ponownie z kontem LocalSystem.',
    True, False);
  AccountPage.Add('LocalService (zalecane, minimalne uprawnienia)');
  AccountPage.Add('LocalSystem (tylko gdy LocalService nie ma dostępu do zdarzeń DNS)');
  if ExpandConstant('{param:ACCOUNT|LocalService}') = 'LocalSystem' then AccountPage.SelectedValueIndex := 1 else AccountPage.SelectedValueIndex := 0;
end;

function ShouldSkipPage(PageID: Integer): Boolean;
begin
  // Aktualizacja sparowanego kolektora nie wymaga ponownego parowania.
  Result := AlreadyPaired and ((PageID = PairPage.ID) or (PageID = PassPage.ID)) and (PairPage.Values[0] = '');
end;

function NextButtonClick(CurPageID: Integer): Boolean;
begin
  Result := True;
  if (CurPageID = ApprovePage.ID) and not ApprovePage.Values[0] then
  begin
    MsgBox('Instalacja kolektora wymaga wyraźnego zatwierdzenia przez administratora serwera.', mbError, MB_OK);
    Result := False;
  end;
  if (CurPageID = PairPage.ID) and not AlreadyPaired and not FileExists(PairPage.Values[0]) then
  begin
    MsgBox('Wskaż istniejący plik parowania (*.dnsmpair).', mbError, MB_OK);
    Result := False;
  end;
  if (CurPageID = PassPage.ID) and (PairPage.Values[0] <> '') and (Trim(PassPage.Values[0]) = '') and (ExpandConstant('{param:PASSFILE|}') = '') then
  begin
    MsgBox('Podaj hasło parowania.', mbError, MB_OK);
    Result := False;
  end;
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  Result := '';
  StopService();
end;

function DoPairing(): Boolean;
var
  PassFile, Pass: String;
  Code: Integer;
begin
  Result := True;
  if PairPage.Values[0] = '' then Exit;
  Pass := Trim(PassPage.Values[0]);
  // Tryb cichy: hasło z pliku wskazanego parametrem /PASSFILE= (plik usuwa wywołujący).
  PassFile := ExpandConstant('{param:PASSFILE|}');
  if PassFile = '' then
  begin
    PassFile := ExpandConstant('{tmp}\pairing.pass'); // {tmp} jest prywatny dla administratora i kasowany po instalacji
    SaveStringToFile(PassFile, Pass, False);
  end;
  Code := RunLogged(CollectorExe(), 'import-pairing "' + PairPage.Values[0] + '" --passphrase-file "' + PassFile + '"');
  if PassFile = ExpandConstant('{tmp}\pairing.pass') then DeleteFile(PassFile);
  Result := Code = 0;
  if not Result and not WizardSilent() then
    MsgBox('Parowanie nie powiodło się (kod ' + IntToStr(Code) + '). Sprawdź hasło i plik parowania, a następnie uruchom instalator ponownie.', mbError, MB_OK);
end;

procedure ConfigureService();
var
  Account: String;
begin
  if AccountPage.SelectedValueIndex = 1 then Account := 'LocalSystem' else Account := 'NT AUTHORITY\LocalService';
  ForceDirectories(Root());
  if not ServiceExists() then
    Sc('create {#ServiceName} binPath= "\"' + CollectorExe() + '\"" start= delayed-auto obj= "' + Account + '" DisplayName= "DNS Monitor Pro - kolektor DNS"')
  else
    Sc('config {#ServiceName} binPath= "\"' + CollectorExe() + '\"" start= delayed-auto obj= "' + Account + '"');
  Sc('description {#ServiceName} "Odczytuje zdarzenia zapytań serwera DNS (ETW, tylko odczyt) i przesyła je szyfrowanym kanałem do DNS Monitor Pro."');
  Sc('sidtype {#ServiceName} unrestricted');
  Sc('failure {#ServiceName} reset= 86400 actions= restart/10000/restart/60000/restart/300000');
  Sc('failureflag {#ServiceName} 1');
  // Katalog danych (bufor, klucze zaszyfrowane DPAPI, dziennik): tylko SYSTEM, Administratorzy i tożsamość usługi.
  RunLogged(ExpandConstant('{sys}\icacls.exe'), '"' + Root() + '" /inheritance:r /grant:r "*S-1-5-18:(OI)(CI)F" "*S-1-5-32-544:(OI)(CI)F" "NT SERVICE\{#ServiceName}:(OI)(CI)M"');
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if CurStep = ssPostInstall then
  begin
    ConfigureService();
    if DoPairing() then
    begin
      if Sc('start {#ServiceName}') <> 0 then
        if not WizardSilent() then
          MsgBox('Nie udało się uruchomić usługi kolektora. Sprawdź dziennik: ' + Root() + '\logs.', mbError, MB_OK);
    end;
  end;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if CurUninstallStep = usUninstall then
  begin
    StopService();
    Sc('delete {#ServiceName}');
    // Sesja ETW kolektora kończy się wraz z usługą; na wszelki wypadek zamykamy ją jawnie.
    RunLogged(ExpandConstant('{sys}\logman.exe'), 'stop "DnsMonitorPro-Collector" -ets');
  end;
  if CurUninstallStep = usPostUninstall then
    DelTree(Root(), True, True, True); // bufor i klucz kolektora nie są potrzebne po odinstalowaniu
end;
