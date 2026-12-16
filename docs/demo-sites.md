# Keep a demo or test site fresh

This page is for anyone who runs a Rock site on sample data, such as a demo, training, or test site. The data counts back from the day you load it, so it slowly ages (see [How a sample database ages](after-install.md#how-a-sample-database-ages)). To make the church look active again, put a blank database back and load the newest data. One command downloads and loads it. The command never names a version, so you can put it in a script and leave it alone.

> **Warning:** Do this only on a site whose data you can throw away. Putting the blank database back deletes everything in the site's database.

## What you need

1. **A Rock site on Windows,** on a Rock major release with packages. The [release list](../release/rock-releases.json) names them.
2. **The [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) on the web server.** It includes `dnx`, which gets the loader from nuget.org and runs it.
3. **A way out to the internet** from the web server, to `api.nuget.org` and `storage.rockrms.com`.
4. **Room in SQL Server.** Each dataset's `databaseSpaceMegabytes` says how much a load needs, data and log files together: [Core 1](../datasets/core-1.json), [Core 3](../datasets/core-3.json), and [Full 7](../datasets/full-7.json). SQL Server 2025 Express allows 50 GB per database. Older Express versions stop at 10 GB. The limit counts data files, not the log. For Full 7, use SQL Server 2025 Express or an edition with no such limit, so the site has room to grow.

## Make the blank database, once

1. Install Rock with a new database. Do not add any people. The loader refuses a database that has more than the five people Rock creates.
2. Turn off real email and texting in Rock. Some of Rock's jobs send reminders after a load (see [Be careful](after-install.md#be-careful)).
3. Set anything else the site needs, such as its public address.
4. Leave the site running for one night. A new Rock runs one-time update jobs on its first evening and night. Sample data is tested only on a Rock that has finished them (decision 170).
5. Back up the database. This backup is your blank database.

When you update Rock, make a new blank database. Put the old one back, start the site so Rock updates it, leave it running for one night, and back it up again.

## Load the newest data

1. Stop the site. Rock keeps settings in memory, so a running site would show old ones after the load.
2. Restore the blank database. Skip this the first time.
3. Run the command on the web server, with your own password:

   ```
   dnx SparkDevNetwork.Rock.SampleData.Cli --yes --prerelease --dataset full-7 --site "C:\inetpub\wwwroot" --login-password "PickOne"
   ```

4. Start the site.

`--site` is the site's folder. The command reads the database, the keys, and the Rock version from there. `--login-password` is the password every sample login gets. Use a strong one on any site other people can reach, because staff logins can see private notes and giving. `--yes` and `--prerelease` belong to `dnx`: they skip its question and let it run a prerelease of the loader.

The command shows the version it chose and where it came from. It exits with 0 only when the data loaded. Otherwise it says why, and the database is as it was. The [loader README](../loader/README.md#loading-a-package) has every option.

After the load, read [After you install](after-install.md) for what Rock's jobs do next.

## A script for all of it

Save this on the web server, change the first six values, and run it as an administrator. To run it on a schedule, use Windows Task Scheduler. It needs `sqlcmd` and IIS's PowerShell module, and your Windows account must be able to restore the database.

> **Warning:** This script replaces the database named in `$database`. Check that name before you run it.

```powershell
$site     = "C:\inetpub\wwwroot"
$appPool  = "DefaultAppPool"
$server   = "localhost"
$database = "RockDemo"
$blank    = "D:\Backups\RockDemo-blank.bak"
$password = "PickOne"

$ErrorActionPreference = "Stop"
Import-Module WebAdministration

# Stop the site, and wait until it has let go of the database.
if ((Get-WebAppPoolState $appPool).Value -ne "Stopped") { Stop-WebAppPool $appPool }
while ((Get-WebAppPoolState $appPool).Value -ne "Stopped") { Start-Sleep -Seconds 1 }

try {
    # Put the blank database back.
    sqlcmd -S $server -E -C -b -Q "ALTER DATABASE [$database] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; RESTORE DATABASE [$database] FROM DISK = N'$blank' WITH REPLACE; ALTER DATABASE [$database] SET MULTI_USER;"
    if ($LASTEXITCODE -ne 0) { throw "The blank database was not restored, so nothing was loaded." }

    # Download the newest sample data and load it.
    dnx SparkDevNetwork.Rock.SampleData.Cli --yes --prerelease --dataset full-7 --site $site --login-password $password
    if ($LASTEXITCODE -ne 0) { throw "The sample data was not loaded. The site has the blank database." }
}
finally {
    Start-WebAppPool $appPool
}
```

## When it does not load

| Message | What to do |
|---|---|
| The database already has people | Restore the blank database first. |
| There is no package for your Rock | The site runs a Rock major release with no packages yet. Update Rock, or wait for a release that covers it. |
| The package needs a newer loader | The server has an older loader. Check that the command has `--prerelease`, and that the server can reach `api.nuget.org`. |
| The signature, size, or checksum does not match | Run it again. If it repeats, [open an issue](https://github.com/SparkDevNetwork/rock-sample-data/issues). Nothing Spark did not sign ever loads. |
| The database cannot be opened | The command signs in the way the site does. If the site's connection string uses Windows sign-in, run the command as an account that can use the database. |
