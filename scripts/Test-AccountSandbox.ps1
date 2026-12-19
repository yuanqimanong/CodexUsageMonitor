#requires -Version 5.1
#requires -PSEdition Desktop
# Run with Windows PowerShell after a Release build. Uses only synthetic file logins.
[CmdletBinding()]
param(
    [string]$CodexExecutable = (Get-Command codex.exe -ErrorAction Stop).Source,
    [string]$ApplicationPath,
    [string]$ConfiguredSandboxHome,
    [switch]$PreferMxc
)

$ErrorActionPreference = 'Stop'
$repository = Split-Path -Parent $PSScriptRoot
if (!$ApplicationPath) {
    $ApplicationPath = Join-Path $repository 'src\CodexUsageMonitor\bin\x64\Release\CodexUsageMonitor.exe'
}
$app = (Resolve-Path -LiteralPath $ApplicationPath).Path
$cli = (Resolve-Path -LiteralPath $CodexExecutable).Path
$output = [IO.Path]::GetFullPath((Join-Path $repository 'artifacts\tests'))
$fixture = Join-Path $output ('sandbox-' + [guid]::NewGuid().ToString('N'))
$homePath = Join-Path $fixture 'home'

function Read-OfficialSandboxConfig {
    $start = New-Object Diagnostics.ProcessStartInfo
    $start.FileName = $cli
    $start.Arguments = 'app-server'
    $start.WorkingDirectory = $homePath
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.RedirectStandardInput = $start.RedirectStandardOutput = $start.RedirectStandardError = $true
    $start.StandardOutputEncoding = [Text.Encoding]::UTF8
    $start.StandardErrorEncoding = [Text.Encoding]::UTF8
    $start.EnvironmentVariables['CODEX_HOME'] = $homePath
    foreach ($key in @('OPENAI_API_KEY', 'CODEX_ACCESS_TOKEN', 'CODEX_API_KEY')) {
        $start.EnvironmentVariables.Remove($key)
    }
    # Windows PowerShell 5.1 creates the redirected writer during Start, before the
    # first JSON request. Match the CLI's UTF-8 protocol even on a UTF-8 console.
    $inputEncoding = [Console]::InputEncoding
    $hasUtf8Preamble = $inputEncoding.CodePage -eq 65001 -and $inputEncoding.GetPreamble().Length -gt 0
    try {
        if ($hasUtf8Preamble) { [Console]::InputEncoding = New-Object Text.UTF8Encoding($false) }
        $child = [Diagnostics.Process]::Start($start)
    } finally {
        if ($hasUtf8Preamble) { [Console]::InputEncoding = $inputEncoding }
    }
    try {
        $null = $child.StandardError.ReadToEndAsync()
        $child.StandardInput.WriteLine('{"id":1,"method":"initialize","params":{"clientInfo":{"name":"sandbox-config-test","version":"1"}}}')
        $child.StandardInput.WriteLine('{"method":"initialized"}')
        $child.StandardInput.WriteLine('{"id":2,"method":"config/read","params":{"includeLayers":false}}')
        $timer = [Diagnostics.Stopwatch]::StartNew()
        while ($timer.ElapsedMilliseconds -lt 20000) {
            $line = $child.StandardOutput.ReadLineAsync()
            $remaining = [Math]::Max(0, [int](20000 - $timer.ElapsedMilliseconds))
            if (!$line.Wait($remaining) -or $null -eq $line.Result) { break }
            try { $message = $line.Result | ConvertFrom-Json -ErrorAction Stop }
            catch { throw 'Cannot decode the official CLI JSON response.' }
            if ($message.id -eq 2) {
                if ($message.error) { throw ('config/read failed with code ' + $message.error.code) }
                $config = $message.result.config
                if ($PreferMxc -and $config.features.prefer_mxc -ne $true) {
                    throw 'The official CLI did not retain the MXC preference.'
                }
                return (@($config.approval_policy, $config.sandbox_mode, $config.windows.sandbox) -join '/')
            }
        }
        throw 'The official app-server did not return its sandbox configuration.'
    } finally {
        $child.StandardInput.Close()
        if (!$child.WaitForExit(2000)) { $child.Kill(); $child.WaitForExit() }
        $child.Dispose()
    }
}

$null = [IO.Directory]::CreateDirectory($homePath)
$previousCli = $env:CODEX_USAGE_MONITOR_CODEX_EXE
try {
    $env:CODEX_USAGE_MONITOR_CODEX_EXE = $cli
    $encoding = New-Object Text.UTF8Encoding($false)
    $policy = "cli_auth_credentials_store = 'file'`napproval_policy = 'on-request'`nsandbox_mode = 'read-only'`n[windows]`nsandbox = 'elevated'`n"
    if ($PreferMxc) { $policy += "[features]`nprefer_mxc = true`n" }
    $configPath = Join-Path $homePath 'config.toml'
    [IO.File]::WriteAllText($configPath, $policy, $encoding)
    $configHash = (Get-FileHash -LiteralPath $configPath -Algorithm SHA256).Hash
    $credential = Join-Path $homePath 'auth.json'
    $assembly = [Reflection.Assembly]::LoadFrom($app)
    $type = $assembly.GetType('CodexUsageMonitor.AccountProfileService')
    $ctor = $type.GetConstructors([Reflection.BindingFlags]'Instance,NonPublic') |
        Where-Object { $_.GetParameters().Count -eq 4 }
    # The independent fixture is never in use by the user's desktop. Inject its own home and vault.
    $argsList = New-Object 'object[]' 4
    $argsList[0] = $homePath.PSObject.BaseObject
    $argsList[1] = (Join-Path $fixture 'vault').PSObject.BaseObject
    $argsList[2] = [Action]{}
    $profiles = $ctor.Invoke($argsList)
    [IO.File]::WriteAllText($credential, '{"auth_mode":"apikey","OPENAI_API_KEY":"fixture-alpha"}', $encoding)
    $profiles.SaveCurrent()
    $alpha = $profiles.ListAccounts()[0].Id
    [IO.File]::WriteAllText($credential, '{"auth_mode":"apikey","OPENAI_API_KEY":"fixture-beta"}', $encoding)
    $profiles.SaveCurrent()
    $beta = ($profiles.ListAccounts() | Where-Object { $_.IsActive }).Id
    if (!$alpha -or !$beta -or $alpha -eq $beta) { throw 'Two distinct account fixtures are required.' }

    # Exercise the production config/read path before switching. An unrelated profile or a
    # multiline example cannot select the credential store for this home.
    foreach ($valid in @(
        "sandbox_mode = 'read-only'",
        "cli_auth_credentials_store = 'file'`n[profiles.unused]`ncli_auth_credentials_store = 'keyring'",
        "cli_auth_credentials_store = 'file'`ndeveloper_instructions = '''`ncli_auth_credentials_store = 'keyring'`n'''"
    )) {
        [IO.File]::WriteAllText($configPath, $valid, $encoding)
        if ($profiles.ListAccounts().Count -ne 2) { throw 'A valid file-store configuration hid the saved accounts.' }
    }
    $authHash = (Get-FileHash -LiteralPath $credential -Algorithm SHA256).Hash
    foreach ($invalid in @("cli_auth_credentials_store = 'keyring'", "cli_auth_credentials_store = 'file'`nmodel [")) {
        [IO.File]::WriteAllText($configPath, $invalid, $encoding)
        $rejected = $false
        try { $profiles.Switch($alpha) } catch { $rejected = $true }
        if (!$rejected -or (Get-FileHash -LiteralPath $credential -Algorithm SHA256).Hash -ne $authHash) {
            throw 'Unsupported storage or invalid TOML allowed a credential change.'
        }
    }
    [IO.File]::WriteAllText($configPath, $policy, $encoding)
    Write-Output 'PASS official TOML configuration: default file, unused profile, multiline text, keyring and malformed TOML'

    $before = Read-OfficialSandboxConfig
    if ($before -ne 'on-request/read-only/elevated') { throw 'Unexpected initial sandbox configuration.' }
    $health = $profiles.CheckHealth($null, $null)
    $expectedMode = if ($PreferMxc) { 'read-only / .*MXC.*elevated' } else { 'read-only / elevated' }
    if ($health -notmatch $expectedMode -or !$health.Contains('API key') -or
        (Get-FileHash -LiteralPath $configPath -Algorithm SHA256).Hash -ne $configHash) {
        throw 'The read-only health check could not identify the effective sandbox and credential kind.'
    }
    Write-Output 'PASS read-only health check with official CLI and missing setup marker'
    # Seed only the synthetic home. Compare owner and DACL, including inheritance flags.
    $sandboxAcls = @{}
    $sections = [Security.AccessControl.AccessControlSections]'Owner, Access'
    foreach ($name in '.sandbox', '.sandbox-secrets', '.sandbox-bin') {
        $dir = [IO.Directory]::CreateDirectory((Join-Path $homePath $name))
        $sandboxAcls[$name] = (Get-Acl -LiteralPath $dir.FullName).GetSecurityDescriptorSddlForm($sections)
    }
    foreach ($targetAccount in @($alpha, $beta)) {
        $profiles.Switch($targetAccount)
        foreach ($name in $sandboxAcls.Keys) {
            $acl = Get-Acl -LiteralPath (Join-Path $homePath $name)
            if ($acl.GetSecurityDescriptorSddlForm($sections) -cne $sandboxAcls[$name]) {
                throw "Switch changed the test sandbox directory owner or DACL: $name"
            }
        }
        $after = Read-OfficialSandboxConfig
        $active = $profiles.ListAccounts() | Where-Object { $_.IsActive }
        if ($active.Id -ne $targetAccount -or $before -ne $after -or
            (Get-FileHash -LiteralPath $configPath -Algorithm SHA256).Hash -ne $configHash) {
            throw 'The active identity, config.toml bytes or effective sandbox configuration differed after switching.'
        }
    }
    Write-Output 'PASS both switches preserved owner and DACL on .sandbox, .sandbox-secrets and .sandbox-bin'
    Write-Output ('PASS both switches preserved config.toml SHA-256 and official config/read: ' + $before)

    # Exercise the full checked path with two distinct custom pet selections.
    $clientType = $assembly.GetType('CodexUsageMonitor.AppServerClient', $true)
    $success = $clientType.GetField('SandboxProbePassed').GetRawConstantValue()
    $checked = $type.GetMethod('SwitchChecked', [Reflection.BindingFlags]'Instance,NonPublic')
    foreach ($item in @(
        @{ from = 'custom:fixture-b'; target = $alpha; expected = $null },
        @{ from = 'custom:fixture-a'; target = $beta; expected = 'custom:fixture-b' },
        @{ from = $null; target = $alpha; expected = 'custom:fixture-a' },
        @{ from = $null; target = $beta; expected = 'custom:fixture-b' }
    )) {
        if ($item.from) {
            $client = [Activator]::CreateInstance($clientType)
            try {
                $client.Start($homePath)
                $null = $client.WriteDesktopPetSelection($client.ReadDesktopPetConfig(), $item.from)
            } finally { $client.Dispose() }
        }
        $report = $checked.Invoke($profiles, @($item.target, $false))
        $client = [Activator]::CreateInstance($clientType)
        try {
            $client.Start($homePath)
            if ($client.ReadDesktopPetConfig().Selection -cne $item.expected) { throw 'Pet readback failed.' }
        } finally { $client.Dispose() }
        if ((Read-OfficialSandboxConfig) -ne $before -or
            ($profiles.ListAccounts() | Where-Object IsActive).Id -ne $item.target) {
            throw 'Checked switch changed sandbox policy or active account.'
        }
        if ($report.Contains($success)) { Write-Output 'PASS sandbox echo in the isolated home' }
        elseif ($PreferMxc) { throw 'No verified read-only echo in the switched home with MXC preferred.' }
        else { Write-Output 'NOTE isolated home has no verified sandbox echo' }
        # A synthetic home has no provisioned Windows secrets. Never copy them.
        # Optionally check the real provisioned sandbox separately after each switch.
        if ($ConfiguredSandboxHome) {
            $probe = [Activator]::CreateInstance($clientType)
            try {
                $probe.Start((Resolve-Path -LiteralPath $ConfiguredSandboxHome).Path)
                if ($probe.ProbeWindowsSandbox() -cne $success) { throw 'Configured Windows sandbox echo failed.' }
            } finally { $probe.Dispose() }
            Write-Output 'PASS configured Windows sandbox readiness and read-only echo after isolated switch'
        }
    }
    Write-Output 'PASS checked A-B-A-B switches with official CLI, distinct custom pets and unchanged sandbox policy'
} finally {
    $env:CODEX_USAGE_MONITOR_CODEX_EXE = $previousCli
    $target = [IO.Path]::GetFullPath($fixture)
    if ([IO.Path]::GetDirectoryName($target) -ne $output -or
        [IO.Path]::GetFileName($target) -notmatch '^sandbox-[0-9a-f]{32}$') {
        throw 'Invalid test cleanup target.'
    }
    # Older Windows CLI builds can briefly retain a child working-directory handle after stdout closes.
    for ($attempt = 0; $attempt -lt 20 -and [IO.Directory]::Exists($target); $attempt++) {
        try { Remove-Item -LiteralPath $target -Recurse -Force -ErrorAction Stop }
        catch [IO.IOException] {
            if ($attempt -eq 19) { throw }
            Start-Sleep -Milliseconds 250
        }
    }
}
