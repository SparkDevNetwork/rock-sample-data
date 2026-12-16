// <copyright>
// Copyright by the Spark Development Network
//
// Licensed under the Rock Community License (the "License");
// you may not use this file except in compliance with the License.
// You may obtain a copy of the License at
//
// http://www.rockrms.com/license
//
// Unless required by applicable law or agreed to in writing, software
// distributed under the License is distributed on an "AS IS" BASIS,
// WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
// See the License for the specific language governing permissions and
// limitations under the License.
// </copyright>
//

using RockSampleData.Loader;
using RockSampleData.Loader.Packages;
using RockSampleData.LoaderCli;

/*
    The loader CLI: loads a dataset package into a fresh Rock database, for servers, developers, and test
    harnesses. Rock's own installer uses the same loader library. The options are in the loader README,
    under "Loading a package".

    It exits with 0 only when it did what it was asked, so a script can trust it (decision D-clilatest-4).
*/
const string everyOption = "Every option: https://github.com/SparkDevNetwork/rock-sample-data/blob/main/loader/README.md#loading-a-package";
const string usage = @"Loads Rock Sample Data into a new Rock database.

Usage:
  rock-sample-data-load --dataset full-7 --site ""C:\inetpub\wwwroot"" [--login-password <password>] [--stable-only]
  rock-sample-data-load --package core-1.zip --site <folder> [...]
  rock-sample-data-load --package core-1.zip --connection ""<connection string>"" [--parts Photos,Giving,...] [--anchor yyyy-MM-dd] [--seed text] [--years 3] [--crowd N] [--check-images] [--check-image-months N] [--check-image-copies <folder>] [--rock <Rock checkout> | --web-config <file>] [--rock-version 21.0.2] [--login-password <password>] [--any-rock] [--dry-run] [--no-checks]
  rock-sample-data-load --connection ""<connection string>"" --calibrate <output file>
  rock-sample-data-load --connection ""<connection string>"" --package core-1.zip --check-cast [--parts Photos,Giving,...]
  rock-sample-data-load --connection ""<connection string>"" --giving-parity [--dataset core-1]

--dataset downloads the newest package Spark hosts for the site's Rock. --package loads a file.
--site reads the Rock version, keys, and connection string of an installed Rock.
" + everyOption;

string[] knownOptions =
{
    "any-rock", "anchor", "calibrate", "check-cast", "check-image-copies", "check-image-months", "check-images", "connection", "crowd", "dataset", "dry-run",
    "giving-parity", "help", "login-password", "no-checks", "package", "parts", "rock", "rock-version", "seed", "site", "stable-only", "web-config", "years"
};

var options = ParseArguments( args, out var strayWord );
if ( options.ContainsKey( "help" ) )
{
    Console.WriteLine( $"Loader {LoaderVersion.Current}\n{usage}" );
    return 0;
}

// A word that belongs to no option is a typo, such as -dry-run with one hyphen, and so is an option this version
// does not know, such as --login-pasword. Loading without it would not be what was asked.
if ( strayWord != null )
{
    Console.Error.WriteLine( $"Nothing was loaded. \"{strayWord}\" is not an option or an option's value. Options start with two hyphens, such as --dry-run. {everyOption}" );
    return 1;
}

var unknownOption = options.Keys.FirstOrDefault( o => !knownOptions.Contains( o, StringComparer.OrdinalIgnoreCase ) );
if ( unknownOption != null )
{
    Console.Error.WriteLine( $"Nothing was loaded. There is no option --{unknownOption}. {everyOption}" );
    return 1;
}

if ( !options.ContainsKey( "connection" ) && !options.ContainsKey( "site" ) )
{
    Console.Error.WriteLine( $"Give the database with --site <Rock site folder> or --connection \"<connection string>\". {everyOption}" );
    return 1;
}

// --dataset without --package downloads the newest package and loads it. With --giving-parity, it names the loaded dataset.
var isDownload = options.ContainsKey( "dataset" ) && !options.ContainsKey( "package" ) && !options.ContainsKey( "giving-parity" ) && !options.ContainsKey( "check-cast" );
var isLoadStarted = false;

try
{
    // --site names an installed Rock's folder. --connection, --web-config, and --rock-version each override what it gives.
    var site = options.TryGetValue( "site", out var siteFolder ) ? new RockSite( siteFolder ) : null;
    var connectionString = options.GetValueOrDefault( "connection" ) ?? site.ReadConnectionString();

    // --calibrate <file> runs the calibration scripts against the database instead of loading anything.
    if ( options.TryGetValue( "calibrate", out var calibrateOutput ) )
    {
        Console.WriteLine( $"Running calibration scripts into {calibrateOutput}" );
        CalibrationRunner.Run( connectionString, calibrateOutput );
        return 0;
    }

    // --giving-parity is the release-time parity test (validation/README.md): after Rock's own Giving Automation
    // job has run on a loaded database, it compares the values Rock wrote with the loader's port.
    if ( options.ContainsKey( "giving-parity" ) )
    {
        var parityDataset = options.GetValueOrDefault( "dataset" ) ?? ( options.TryGetValue( "package", out var parityPackage ) ? SampleDataPackage.Open( parityPackage ).Manifest.Dataset : "core-1" );
        Console.WriteLine( $"Checking giving attributes against Rock's job (SampleData:{parityDataset})" );
        return DatasetLoader.CheckGivingParity( connectionString, parityDataset, new ConsoleProgress() ) == 0 ? 0 : 1;
    }

    if ( !options.TryGetValue( "package", out var packagePath ) && !isDownload )
    {
        Console.Error.WriteLine( "Give the package to load with --package <file.zip>, or --dataset <name> to download the newest one. The builder (builder/) writes packages." );
        return 1;
    }

    // Rock's PasswordKey fills the check scanner's matching fields. It comes from the site, or from a Rock
    // checkout's RockWeb/web.config: --rock <checkout folder>, or the ROCK_PATH environment variable. --web-config
    // names the file directly.
    var rockPath = options.GetValueOrDefault( "rock" ) ?? Environment.GetEnvironmentVariable( "ROCK_PATH" );
    var webConfig = options.GetValueOrDefault( "web-config" ) ?? site?.WebConfigPath ?? ( string.IsNullOrEmpty( rockPath ) ? null : Path.Combine( rockPath, "RockWeb", "web.config" ) );

    // The database's Rock version: --rock-version, the site's, or the built checkout's RockWeb\bin\Rock.Version.dll.
    var rockVersionAssembly = string.IsNullOrEmpty( rockPath ) ? null : Path.Combine( rockPath, "RockWeb", "bin", $"{RockVersionInfo.AssemblyName}.dll" );
    var rockVersion = options.GetValueOrDefault( "rock-version" )
        ?? site?.ReadRockVersion()
        ?? ( rockVersionAssembly != null && File.Exists( rockVersionAssembly ) ? RockVersionInfo.Read( rockVersionAssembly ) : null );

    var loginPasswordHash = options.TryGetValue( "login-password", out var loginPassword ) ? HashLoginPassword( loginPassword ) : null;
    var package = isDownload
        ? await DownloadNewest( options["dataset"], connectionString, rockVersion, options.ContainsKey( "stable-only" ) )
        : SampleDataPackage.Open( packagePath );

    // --parts names the parts to load, by SampleDataPart name, comma separated. Without it, a download loads every
    // part, as Rock's installer block does. A package file loads every part except check images, the slowest
    // step, which --check-images and the two options below turn on.
    var isCheckImagesDrawn = options.ContainsKey( "check-images" ) || options.ContainsKey( "check-image-months" ) || options.ContainsKey( "check-image-copies" );
    var parts = options.TryGetValue( "parts", out var partNames )
        ? ParseParts( partNames )
        : SampleDataParts.All.Select( p => p.Part ).Where( p => isDownload || p != SampleDataPart.CheckImages ).ToList();
    if ( isCheckImagesDrawn && !parts.Contains( SampleDataPart.CheckImages ) )
    {
        parts.Add( SampleDataPart.CheckImages );
    }

    // --check-cast checks the package's Cast expectations (giving and achievements) against an already loaded database.
    if ( options.ContainsKey( "check-cast" ) )
    {
        Console.WriteLine( "Checking Cast expectations" );
        return DatasetLoader.CheckCastExpectations( connectionString, package, parts, new ConsoleProgress() ) == 0 ? 0 : 1;
    }

    var loadOptions = new DatasetLoadOptions
    {
        Anchor = options.TryGetValue( "anchor", out var anchor ) ? DateTime.Parse( anchor ) : null,
        Seed = options.GetValueOrDefault( "seed", "rock-sample-data" ),
        HistoryYears = int.Parse( options.GetValueOrDefault( "years", "3" ) ),
        CrowdHouseholds = options.TryGetValue( "crowd", out var crowd ) ? int.Parse( crowd ) : null,
        Parts = parts,
        Progress = new ConsoleProgress(),
        CheckImageMonths = options.TryGetValue( "check-image-months", out var months ) ? int.Parse( months ) : null,
        CheckImageCopyFolder = options.GetValueOrDefault( "check-image-copies" ),
        RockWebConfigPath = webConfig,
        RockVersion = rockVersion,
        LoginPasswordHash = loginPasswordHash,
        IsDryRun = options.ContainsKey( "dry-run" ),
        IsAnyRockVersionAllowed = options.ContainsKey( "any-rock" ),

        // --no-checks loads the way Rock's installer block does, for measuring install time and disk space. A download always does.
        IsCastExpectationsChecked = !isDownload && !options.ContainsKey( "no-checks" )
    };

    isLoadStarted = true;
    DatasetLoader.Load( connectionString, package, loadOptions );
    if ( isDownload && !loadOptions.IsDryRun )
    {
        SaveSampleDataDate( connectionString );
    }

    return 0;
}
catch ( Exception ex ) when ( isDownload && !isLoadStarted )
{
    // SQL Server puts each error on its own line.
    Console.Error.WriteLine( $"Nothing was loaded. {ex.Message.ReplaceLineEndings( " " )}" );
    return 1;
}
catch ( InvalidDataException ex )
{
    Console.Error.WriteLine( $"The package cannot be loaded. {ex.Message}" );
    return 1;
}
catch ( RockVersionMismatchException ex )
{
    Console.Error.WriteLine( $"Nothing was loaded. {ex.Message} For a development database, pass --any-rock to load anyway." );
    return 1;
}
catch ( DatabaseNotReadyException ex )
{
    Console.Error.WriteLine( $"Nothing was loaded. {ex.Message}" );
    return 1;
}
catch ( ArgumentException ex )
{
    Console.Error.WriteLine( ex.Message );
    return 1;
}
catch ( Exception ex )
{
    Console.Error.WriteLine( $"Load failed and was rolled back: {ex.Message}" );
    if ( ex.Data[DatasetLoader.RollbackErrorKey] is { } rollbackError )
    {
        Console.Error.WriteLine( $"The rollback reported an error too: {( rollbackError as Exception )?.Message ?? rollbackError}" );
    }

    return 1;
}

/// <summary>
/// Downloads the newest hosted package of a dataset for the database's Rock, after checking that the database can
/// take sample data. The load checks it again.
/// </summary>
static async Task<SampleDataPackage> DownloadNewest( string dataset, string connectionString, string rockVersion, bool isStableOnly )
{
    Console.WriteLine( $"Loader {LoaderVersion.Current}" );
    if ( RockVersionInfo.MajorOf( rockVersion ) == null )
    {
        throw new ArgumentException( "--dataset needs the Rock version to choose a package. Give --site <Rock site folder>, or --rock-version, such as --rock-version 21.0.2." );
    }

    var readiness = DatasetLoader.CheckDatabase( connectionString );
    if ( !readiness.IsReady )
    {
        throw new InvalidOperationException( string.Join( " ", readiness.Problems ) );
    }

    using var hosted = new HostedPackages();
    var newest = await hosted.FindNewestAsync( dataset, rockVersion, isStableOnly );
    Console.WriteLine( $"The newest {newest.Name} for Rock {newest.RockMajor} is {newest.Version}, from {HostedPackages.AddressOf( newest )}" );
    var package = await hosted.DownloadAsync( newest );
    Console.WriteLine( $"Downloaded {newest.Size / 1048576.0:N0} MB. The size and checksum match the signed index." );
    return package;
}

/// <summary>
/// Sets Rock's sample data date after a load. The data is already saved, so a failure here is only a warning.
/// </summary>
static void SaveSampleDataDate( string connectionString )
{
    try
    {
        SampleDataDate.Save( connectionString );
        Console.WriteLine( "Set Rock's sample data date, so Rock's impact statistics leave this site out." );
    }
    catch ( Exception ex )
    {
        Console.Error.WriteLine( $"Warning: the sample data loaded, but Rock's sample data date was not set. {ex.Message}" );
    }
}

/// <summary>
/// Reads a comma-separated list of part names, such as "Photos,SmallGroups", in any case.
/// </summary>
static List<SampleDataPart> ParseParts( string names )
{
    var parts = new List<SampleDataPart>();
    foreach ( var name in names.Split( ',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries ) )
    {
        if ( !Enum.TryParse<SampleDataPart>( name, true, out var part ) || !Enum.IsDefined( part ) )
        {
            throw new ArgumentException( $"--parts has \"{name}\", which is not a part. The parts are {string.Join( ", ", SampleDataParts.All.Select( p => p.Part ) )}." );
        }

        parts.Add( part );
    }

    return parts;
}

/// <summary>
/// Hashes the password every sample login uses the way Rock's Database login does (decision 180): BCrypt at
/// Rock's default cost of 11, in the $2a$ form Rock's BCrypt library reads. A site with another cost setting
/// rehashes it the first time someone signs in.
/// </summary>
static string HashLoginPassword( string password )
{
    if ( string.IsNullOrWhiteSpace( password ) || password == "true" )
    {
        throw new ArgumentException( "--login-password needs a password. Leave it out to load no logins." );
    }

    return BCrypt.Net.BCrypt.HashPassword( password, BCrypt.Net.BCrypt.GenerateSalt( 11, 'a' ) );
}

/// <summary>
/// Reads "--name value" pairs and bare "--flag" switches. The first word that is neither is the stray word.
/// </summary>
static Dictionary<string, string> ParseArguments( string[] args, out string strayWord )
{
    strayWord = null;
    var result = new Dictionary<string, string>( StringComparer.OrdinalIgnoreCase );
    for ( var i = 0; i < args.Length; i++ )
    {
        if ( !args[i].StartsWith( "--" ) )
        {
            strayWord ??= args[i];
            continue;
        }

        var name = args[i].Substring( 2 );
        var hasValue = i + 1 < args.Length && !args[i + 1].StartsWith( "--" );
        result[name] = hasValue ? args[++i] : "true";
    }

    return result;
}
