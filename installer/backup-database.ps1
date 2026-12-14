<#
.SYNOPSIS
    Backs up the Shmesh POS database on this computer before the installer changes anything.

.DESCRIPTION
    The installer runs this when it finds a database from an earlier install, using that install's own PostgreSQL
    tools (-PgDir) while its service is still running. The backup is a pg_dump in custom format, the same kind the
    POS makes every day, written to -BackupDir as shmesh_pos_<date>_<time>_before-update.backup and read back
    with pg_restore to check it.

    Exit code 0: the backup was made, or there is nothing to back up (no database service, or the database was
    never created). Exit code 1: the backup failed; the installer then stops without changing anything.

    Must run on Windows PowerShell 5.1, which every supported Windows has. Passwords are never logged.
#>
param(
    [Parameter(Mandatory = $true)][string]$PgDir,
    [Parameter(Mandatory = $true)][string]$DataDir,
    [Parameter(Mandatory = $true)][string]$BackupDir,
    [string]$ServiceName = "ShmeshPOS-Database",
    [string]$Database = "shmesh_pos",
    [string]$AppUser = "shmesh_pos",
    [string]$ExistingConfig,
    [string]$LogFile
)

$ErrorActionPreference = "Stop"
$bin = Join-Path $PgDir "bin"
$adminFile = Join-Path (Split-Path $DataDir -Parent) "database-admin.txt"
$settingsFile = Join-Path $DataDir "shmeshpos.conf"

function Write-Log([string]$Message) {
    $line = "{0:yyyy-MM-dd HH:mm:ss} {1}" -f (Get-Date), $Message
    Write-Host $line
    if ($LogFile) { Add-Content -Path $LogFile -Value $line -Encoding UTF8 }
}

# Runs a PostgreSQL tool and returns its output lines; throws on a non-zero exit code. Windows PowerShell turns
# native stderr into errors when ErrorActionPreference is Stop, so relax it for the call.
function Invoke-Pg([string]$Tool, [string[]]$Arguments, [switch]$Quiet) {
    $exe = Join-Path $bin $Tool
    $previous = $ErrorActionPreference
    $ErrorActionPreference = "Continue"
    try { $output = & $exe @Arguments 2>&1 | ForEach-Object { "$_" } }
    finally { $ErrorActionPreference = $previous }
    if ($LASTEXITCODE -ne 0) {
        foreach ($line in $output) { Write-Log "  $line" }
        throw "$Tool failed (exit code $LASTEXITCODE). See the lines above."
    }
    if (-not $Quiet) { foreach ($line in $output) { Write-Log "  $line" } }
    return $output
}

function Read-AdminFile([string]$Key) {
    if (-not (Test-Path $adminFile)) { return $null }
    $match = Select-String -Path $adminFile -Pattern ("^" + [regex]::Escape($Key) + ":\s*(\S+)") | Select-Object -First 1
    if ($match) { return $match.Matches[0].Groups[1].Value }
    return $null
}

function Get-ClusterPort {
    if (Test-Path $settingsFile) {
        $match = Select-String -Path $settingsFile -Pattern "^\s*port\s*=\s*(\d+)" | Select-Object -Last 1
        if ($match) { return [int]$match.Matches[0].Groups[1].Value }
    }
    return 5432
}

# The register login from this computer's settings file, used when the superuser password is not on file.
function Get-ConfigLogin {
    if (-not $ExistingConfig -or -not (Test-Path $ExistingConfig)) { return $null }
    try {
        $connection = (Get-Content $ExistingConfig -Raw | ConvertFrom-Json).ConnectionStrings.ShmeshPos
        $builder = New-Object System.Data.Common.DbConnectionStringBuilder
        # set_ConnectionString, not ".ConnectionString =": PowerShell would add a key of that name instead of parsing.
        $builder.set_ConnectionString($connection)
        if ($builder.ContainsKey("Password") -and $builder.ContainsKey("Username")) {
            return @{ User = [string]$builder["Username"]; Password = [string]$builder["Password"] }
        }
    } catch {
        Write-Log "Could not read the login from ${ExistingConfig}: $($_.Exception.Message)"
    }
    return $null
}

$partial = $null
try {
    Write-Log "Backup before the update: $DataDir"

    $service = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
    if (-not $service) {
        # Uninstalled earlier, or a first install that never finished. Setup itself does not change the data;
        # the POS makes its own backup before it updates a database from an older version.
        Write-Log "The $ServiceName service is not installed, so no backup is made by setup."
        exit 0
    }

    $port = Get-ClusterPort
    if ($service.Status -ne "Running") {
        Write-Log "Starting $ServiceName to back up the database..."
        Start-Service -Name $ServiceName
    }
    $ready = $false
    for ($i = 0; $i -lt 60 -and -not $ready; $i++) {
        & (Join-Path $bin "pg_isready.exe") -h localhost -p $port -q
        if ($LASTEXITCODE -eq 0) { $ready = $true } else { Start-Sleep -Seconds 1 }
    }
    if (-not $ready) { throw "The database server is not answering on port $port, so it could not be backed up." }

    # The superuser from database-admin.txt, then the register login from the settings file (it owns the database).
    $logins = @()
    $superPassword = Read-AdminFile "Superuser password"
    if ($superPassword) { $logins += @{ User = "postgres"; Password = $superPassword } }
    $configLogin = Get-ConfigLogin
    if ($configLogin) { $logins += $configLogin }
    if ($logins.Count -eq 0) { throw "No database password was found in $adminFile or in the register's settings file." }

    # psql does not fill in :'variables' for -c, so the name goes in as a quoted literal.
    $literal = "'" + $Database.Replace("'", "''") + "'"
    $user = $null
    try {
        foreach ($login in $logins) {
            $env:PGPASSWORD = $login.Password
            try {
                $found = Invoke-Pg "psql.exe" @("-X", "-q", "-t", "-A", "-w", "-h", "localhost", "-p", "$port", "-U", $login.User,
                    "-d", "postgres", "-v", "ON_ERROR_STOP=1", "-c", "SELECT count(*) FROM pg_database WHERE datname = $literal") -Quiet
                $user = $login.User
                break
            } catch {
                Write-Log "Could not connect as $($login.User)."
            }
        }
        if (-not $user) { throw "Could not connect to the database server with the passwords on this computer." }

        if ((@($found) -join "").Trim() -ne "1") {
            Write-Log "There is no $Database database yet, so there is nothing to back up."
            exit 0
        }

        New-Item -ItemType Directory -Force $BackupDir | Out-Null
        $file = Join-Path $BackupDir ("{0}_{1:yyyyMMdd_HHmmss}_before-update.backup" -f $Database, (Get-Date))
        $partial = "$file.partial"
        Write-Log "Backing up $Database to $file ..."
        Invoke-Pg "pg_dump.exe" @("--host", "localhost", "--port", "$port", "--username", $user, "--dbname", $Database,
            "--format", "custom", "--no-password", "--file", $partial)
    } finally {
        Remove-Item Env:PGPASSWORD -ErrorAction SilentlyContinue
    }

    if (-not (Test-Path $partial) -or (Get-Item $partial).Length -eq 0) { throw "pg_dump wrote no backup file." }

    # Read the backup's table of contents back, so a damaged or cut-off file is noticed now and not at restore time.
    $contents = Invoke-Pg "pg_restore.exe" @("--list", $partial) -Quiet
    # No tables is normal for a database the POS has never been started on.
    $tables = @($contents | Where-Object { $_ -match "\sTABLE DATA\s" }).Count

    Move-Item $partial $file
    $partial = $null
    Write-Log ("Backup finished: {0} ({1:N0} bytes, data of {2} tables)." -f $file, (Get-Item $file).Length, $tables)
    exit 0
}
catch {
    Write-Log "ERROR: $($_.Exception.Message)"
    if ($partial -and (Test-Path $partial)) { Remove-Item $partial -Force -ErrorAction SilentlyContinue }
    exit 1
}
