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

using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

using RockSampleData.Loader;
using RockSampleData.Loader.Packages;
using RockSampleData.LoaderCli;

/*
    The loader CLI check:

      dotnet run --project loader-cli-check

    The download checks answer the CLI's requests here, so they need no network. published-index.json is
    the prerelease index of v0.1.0-alpha.19 as it was hosted, with Spark's signature, so the whole path from
    the index to the chosen package runs on a real one. The checks that need other entries sign them with a
    key made for this run, which the shipped loader never trusts. If sampledata-index-1 ever leaves
    release/index-signing-keys.json, save an index signed with a key that is still there in its place.
    The site checks write a small web.config into a temporary folder, laid out as a Rock install is.
*/

const string packageFolder = "https://storage.rockrms.com/sampledata/packages/";

// Every temporary file this run makes goes here, the downloads' too, so a check can see whether any was left.
var scratch = Directory.CreateTempSubdirectory( "rock-sample-data-cli-check-" ).FullName;
var downloads = Directory.CreateDirectory( Path.Combine( scratch, "downloads" ) ).FullName;
Environment.SetEnvironmentVariable( "TMP", downloads );
Environment.SetEnvironmentVariable( "TMPDIR", downloads );

var publishedIndex = File.ReadAllText( Path.Combine( AppContext.BaseDirectory, "published-index.json" ) );
var changedIndex = JsonNode.Parse( publishedIndex );
changedIndex["signed"]["payload"] = Convert.ToBase64String( Encoding.UTF8.GetBytes( Encoding.UTF8.GetString( Convert.FromBase64String( ( string ) changedIndex["signed"]["payload"] ) ).Replace( "0.1.0-alpha.19", "0.1.0-alpha.18" ) ) );

using var signer = ECDsa.Create( ECCurve.NamedCurves.nistP256 );
var point = signer.ExportParameters( false ).Q;
var package = Package();

(string Name, string Actual, string Expected)[] checks =
[
    ("The newest package from the hosted prerelease index, with no stable index",
        await Newest( [("index-prerelease.json", publishedIndex)], "core-1", "21.0.3" ),
        $"0.1.0-alpha.19|21|{packageFolder}v0.1.0-alpha.19/rock-21/core-1.zip"),
    ("The same for Rock 20, with the dataset in other letters",
        await Newest( [("index-prerelease.json", publishedIndex)], "Full-7", "20.0.10" ),
        $"0.1.0-alpha.19|20|{packageFolder}v0.1.0-alpha.19/rock-20/full-7.zip"),
    ("Stable releases only, with none published",
        await Newest( [("index-prerelease.json", publishedIndex)], "core-1", "21.0.2", isStableOnly: true ),
        "InvalidDataException|No stable sample data release is published yet. Leave out --stable-only to use the newest prerelease."),
    ("No index at all",
        await Newest( [], "core-1", "21.0.2" ),
        "InvalidDataException|No sample data packages are published yet."),
    ("An index that was changed after it was signed",
        await Newest( [("index-prerelease.json", changedIndex.ToJsonString())], "core-1", "21.0.2" ),
        "InvalidDataException|The package index's signature does not match its contents, so it was not used."),
    ("A changed stable index, with a good prerelease index",
        await Newest( [("index.json", changedIndex.ToJsonString()), ("index-prerelease.json", publishedIndex)], "core-1", "21.0.2" ),
        "InvalidDataException|The package index's signature does not match its contents, so it was not used."),
    ("An index that answers with a redirect",
        await Newest( [("index.json", "302")], "core-1", "21.0.2" ),
        $"InvalidDataException|{packageFolder}index.json answered 302 instead of sending the file."),
    ("An index that answers with an error, with a good prerelease index",
        await Newest( [("index.json", "503"), ("index-prerelease.json", publishedIndex)], "core-1", "21.0.2" ),
        $"InvalidDataException|{packageFolder}index.json answered 503 instead of sending the file."),

    ("The highest version wins: a stable release over its own prerelease",
        Choose( "core-1", "21.0.2", Entry( "1.0.0" ), Entry( "1.0.0-rc.1" ) ),
        "1.0.0"),
    ("The highest version wins: a later prerelease over the stable release",
        Choose( "core-1", "21.0.2", Entry( "1.0.0" ), Entry( "1.1.0-beta.10" ), Entry( "1.1.0-beta.9" ) ),
        "1.1.0-beta.10"),
    ("A newest package that needs a newer loader is refused, not swapped for an older one",
        Choose( "core-1", "21.0.2", Entry( "1.0.0" ), Entry( "99.0.0", minimumLoader: "99.0.0" ) ),
        $"InvalidDataException|The newest core-1 package, 99.0.0, needs loader 99.0.0 or newer, and this is loader {LoaderVersion.Current}. Run the newest loader. If a release just came out, nuget.org can take a few minutes to list its loader, so try again soon."),
    ("A newer package for another Rock is not considered",
        Choose( "core-1", "21.0.2", Entry( "1.0.0" ), Entry( "1.1.0", rockMajor: 22 ) ),
        "1.0.0"),
    ("No package for this Rock",
        Choose( "core-1", "19.1.0", Entry( "1.0.0" ), Entry( "1.0.0", rockMajor: 20 ) ),
        "InvalidDataException|There is no hosted core-1 package for Rock 19.1.0. There are packages for Rock 20, 21."),
    ("No such dataset",
        Choose( "core-9", "21.0.2", Entry( "1.0.0" ) ),
        "InvalidDataException|There is no hosted dataset \"core-9\". The datasets are core-1."),

    ("A download that matches its entry opens",
        await Download( package, Entry( "1.0.0", package ) ),
        "core-1"),
    ("A download with one byte changed",
        await Download( Changed( package ), Entry( "1.0.0", package ) ),
        "InvalidDataException|The downloaded package does not match its checksum in the package index. The download may be damaged. Try again."),
    ("A download that is cut short",
        await Download( package[..^5], Entry( "1.0.0", package ) ),
        $"InvalidDataException|The downloaded package is {package.Length - 5:N0} bytes, and the package index says {package.Length:N0}. The download may be damaged. Try again."),
    ("A download that is too large",
        await Download( [.. package, 0], Entry( "1.0.0", package ) ),
        $"InvalidDataException|{packageFolder}v1.0.0/rock-21/core-1.zip is larger than the {package.Length:N0} bytes expected."),
    ("A package that is not there",
        await Download( null, Entry( "1.0.0", package ) ),
        $"InvalidDataException|The package index lists {packageFolder}v1.0.0/rock-21/core-1.zip, but there is no file there."),
    ("A package on another server",
        await Download( package, Entry( "1.0.0", package, "https://example.org/core-1.zip" ) ),
        "InvalidDataException|https://example.org/core-1.zip is not in Spark's sample data package storage, so it was not downloaded."),
    ("A package outside the package folder",
        await Download( package, Entry( "1.0.0", package, "../other/core-1.zip" ) ),
        "InvalidDataException|https://storage.rockrms.com/sampledata/other/core-1.zip is not in Spark's sample data package storage, so it was not downloaded."),
    ("No download leaves a temporary file",
        Directory.GetFiles( downloads ).Length.ToString(),
        "0"),

    ("A site whose web.config names another file for its connection strings",
        Site( "<connectionStrings configSource=\"web.ConnectionStrings.config\" />", "<connectionStrings><add name=\"Other\" connectionString=\"Server=no\" /><add name=\"RockContext\" connectionString=\"Data Source=db1;Initial Catalog=Rock\" /></connectionStrings>" ),
        "Data Source=db1;Initial Catalog=Rock;Trust Server Certificate=True"),
    ("A site with its connection strings in web.config",
        Site( "<connectionStrings><add name=\"RockContext\" connectionString=\"Data Source=db2;Initial Catalog=Rock\" /></connectionStrings>" ),
        "Data Source=db2;Initial Catalog=Rock;Trust Server Certificate=True"),
    ("A site with no RockContext connection string",
        Site( "<connectionStrings><add name=\"Other\" connectionString=\"Server=no\" /></connectionStrings>" ),
        "InvalidDataException|SITE\\web.config has no RockContext connection string. Give one with --connection."),
    ("A folder that is not a site",
        Site( null ),
        "ArgumentException|There is no Rock site at SITE: it has no web.config.")
];

var failures = 0;
foreach ( var (name, actual, expected) in checks )
{
    var isMatch = actual == expected;
    failures += isMatch ? 0 : 1;
    Console.WriteLine( isMatch ? $"pass  {name}" : $"FAIL  {name}\n      expected {expected}\n      actual   {actual}" );
}

Directory.Delete( scratch, true );
Console.WriteLine( failures == 0 ? $"All {checks.Length} checks pass." : $"{failures} of {checks.Length} checks fail." );
return failures == 0 ? 0 : 1;

// The package the CLI chooses from these hosted files, named as they are in package storage. Content of three digits is
// an answer with that status.
static Task<string> Newest( (string Name, string Content)[] files, string dataset, string rockVersion, bool isStableOnly = false ) => Read( async () =>
{
    using var hosted = new HostedPackages( new Storage( files.ToDictionary( f => packageFolder + f.Name, f => Encoding.UTF8.GetBytes( f.Content ) ) ) );
    var newest = await hosted.FindNewestAsync( dataset, rockVersion, isStableOnly );
    return $"{newest.Version}|{newest.RockMajor}|{HostedPackages.AddressOf( newest )}";
} );

// The version the CLI chooses from these entries.
string Choose( string dataset, string rockVersion, params JsonObject[] entries ) =>
    Read( () => Task.FromResult( HostedPackages.ChooseNewest( Signed( entries ), dataset, rockVersion ).Version ) ).Result;

// The dataset of the package the CLI downloads for an entry, when package storage answers with these bytes, or with a 404 for null.
Task<string> Download( byte[] served, JsonObject entry ) => Read( async () =>
{
    var listed = Signed( entry ).Single();
    using var hosted = new HostedPackages( new Storage( served == null ? [] : new() { [HostedPackages.AddressOf( listed ).AbsoluteUri] = served } ) );
    return ( await hosted.DownloadAsync( listed ) ).Manifest.Dataset;
} );

// The connection string the CLI reads from a site whose web.config has this connectionStrings section. Null makes no web.config.
string Site( string section, string connectionStringsFile = null )
{
    var folder = Directory.CreateDirectory( Path.Combine( scratch, Guid.NewGuid().ToString( "N" ) ) ).FullName;
    if ( section != null )
    {
        File.WriteAllText( Path.Combine( folder, "web.config" ), $"<configuration>{section}</configuration>" );
    }

    if ( connectionStringsFile != null )
    {
        File.WriteAllText( Path.Combine( folder, "web.ConnectionStrings.config" ), connectionStringsFile );
    }

    return Read( () => Task.FromResult( new RockSite( folder ).ReadConnectionString() ) ).Result.Replace( folder, "SITE" );
}

// One index entry. A package gives the entry its size and checksum.
static JsonObject Entry( string version, byte[] package = null, string url = null, int rockMajor = 21, string minimumLoader = "0.1.0-alpha.1" ) => new JsonObject
{
    ["dataset"] = "core-1",
    ["name"] = "Core 1",
    ["version"] = version,
    ["url"] = url ?? $"v{version}/rock-{rockMajor}/core-1.zip",
    ["sha256"] = Convert.ToHexStringLower( SHA256.HashData( package ?? [] ) ),
    ["size"] = package?.Length ?? 0,
    ["rockMajor"] = rockMajor,
    ["minimumLoaderVersion"] = minimumLoader,
    ["rockVersion"] = $"{rockMajor}.0.0"
};

// Signs an index of these entries with this run's key, as the release workflow signs one with Spark's, and reads it.
IReadOnlyList<SampleDataPackageIndexEntry> Signed( params JsonObject[] entries )
{
    var payload = Encoding.UTF8.GetBytes( new JsonObject { ["formatVersion"] = 1, ["packages"] = new JsonArray( entries ) }.ToJsonString() );
    var file = new JsonObject
    {
        ["signed"] = new JsonObject
        {
            ["keyId"] = "run",
            ["algorithm"] = "ES256",
            ["payload"] = Convert.ToBase64String( payload ),
            ["signature"] = Convert.ToBase64String( signer.SignData( payload, HashAlgorithmName.SHA256 ) )
        }
    };

    return SampleDataPackageIndex.Parse( file.ToJsonString(), [new IndexSigningKey( "run", point.X, point.Y )] ).Packages;
}

// The smallest package the loader opens: a package.json that lists no files.
static byte[] Package()
{
    using var stream = new MemoryStream();
    using ( var zip = new ZipArchive( stream, ZipArchiveMode.Create, true ) )
    using ( var writer = new StreamWriter( zip.CreateEntry( "package.json" ).Open() ) )
    {
        writer.Write( "{ \"formatVersion\": 1, \"dataset\": \"core-1\", \"files\": {} }" );
    }

    return stream.ToArray();
}

static byte[] Changed( byte[] bytes )
{
    var changed = ( byte[] ) bytes.Clone();
    changed[^1] ^= 1;
    return changed;
}

// The read's result, or the exception's type and message when it is refused.
static async Task<string> Read( Func<Task<string>> read )
{
    try
    {
        return await read();
    }
    catch ( Exception ex )
    {
        return $"{ex.GetType().Name}|{ex.Message}";
    }
}

/// <summary>
/// Stands in for package storage: answers each address with its file, a 404 when it has none, and a status alone when the
/// file is three digits.
/// </summary>
internal sealed class Storage : HttpMessageHandler
{
    private readonly Dictionary<string, byte[]> _files;

    public Storage( Dictionary<string, byte[]> files )
    {
        _files = files;
    }

    protected override Task<HttpResponseMessage> SendAsync( HttpRequestMessage request, CancellationToken cancellationToken )
    {
        if ( !_files.TryGetValue( request.RequestUri.AbsoluteUri, out var file ) )
        {
            return Task.FromResult( new HttpResponseMessage( HttpStatusCode.NotFound ) );
        }

        return Task.FromResult( file.Length == 3
            ? new HttpResponseMessage( ( HttpStatusCode ) int.Parse( Encoding.UTF8.GetString( file ) ) )
            : new HttpResponseMessage( HttpStatusCode.OK ) { Content = new ByteArrayContent( file ) } );
    }
}
