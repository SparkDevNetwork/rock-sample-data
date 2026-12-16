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

using System.Net;
using System.Security.Cryptography;
using System.Text;

using RockSampleData.Loader;
using RockSampleData.Loader.Packages;

namespace RockSampleData.LoaderCli
{
    /// <summary>
    /// Spark's hosted packages: finds the newest one for a dataset and a Rock, and downloads it. It follows
    /// the rules of Rock's Sample Data Installer block (decision D-clilatest-1).
    /// </summary>
    internal sealed class HostedPackages : IDisposable
    {
        /*
            12/16/26 - CLAUDE

            The package location is fixed in code, with no option to change it, as in Rock's installer
            block. Downloads refuse redirects and any address outside this folder, and stop at a size and
            time limit. The index is read only when Spark signed it, and a package only when it matches
            the size and SHA-256 in that index.

            Reason: Only download sample data from Spark's package storage.
        */
        private static readonly Uri Folder = new Uri( "https://storage.rockrms.com/sampledata/packages/" );

        private const string StableIndex = "index.json";

        private const string PrereleaseIndex = "index-prerelease.json";

        private const long MaxIndexBytes = 1024 * 1024;

        private static readonly TimeSpan IndexTimeLimit = TimeSpan.FromSeconds( 30 );

        private static readonly TimeSpan PackageTimeLimit = TimeSpan.FromMinutes( 10 );

        private readonly HttpClient _client;

        public HostedPackages() : this( new SocketsHttpHandler { AllowAutoRedirect = false } )
        {
        }

        /// <summary>
        /// Uses another message handler. Only the checks in loader-cli-check/ pass one, to answer without a network.
        /// </summary>
        internal HostedPackages( HttpMessageHandler handler )
        {
            // Each download has its own time limit, which covers the body too. HttpClient's covers only the headers.
            _client = new HttpClient( handler ) { Timeout = Timeout.InfiniteTimeSpan };
        }

        public void Dispose() => _client.Dispose();

        /// <summary>
        /// Where a package is downloaded from. Its URL in the index is relative to the package folder.
        /// </summary>
        public static Uri AddressOf( SampleDataPackageIndexEntry entry ) => new Uri( Folder, entry.Url );

        /// <summary>
        /// Finds the newest package of a dataset for a Rock, in the stable index and, unless only stable releases
        /// are wanted, the prerelease index.
        /// </summary>
        /// <exception cref="InvalidDataException">An index is not one Spark signed, or no package fits (see <see cref="ChooseNewest"/>).</exception>
        public async Task<SampleDataPackageIndexEntry> FindNewestAsync( string dataset, string rockVersion, bool isStableOnly )
        {
            var entries = new List<SampleDataPackageIndexEntry>();
            foreach ( var name in isStableOnly ? new[] { StableIndex } : new[] { StableIndex, PrereleaseIndex } )
            {
                // An index that is not there is not published yet, so it adds nothing.
                using var index = new MemoryStream();
                if ( await TryDownloadAsync( new Uri( Folder, name ), index, MaxIndexBytes, IndexTimeLimit ) )
                {
                    entries.AddRange( SampleDataPackageIndex.Parse( Encoding.UTF8.GetString( index.ToArray() ) ).Packages );
                }
            }

            if ( entries.Count == 0 )
            {
                throw new InvalidDataException( isStableOnly
                    ? "No stable sample data release is published yet. Leave out --stable-only to use the newest prerelease."
                    : "No sample data packages are published yet." );
            }

            return ChooseNewest( entries, dataset, rockVersion );
        }

        /// <summary>
        /// Chooses the entry with the highest version for a dataset and a Rock's major release. When that one
        /// needs a newer loader, it says so instead of choosing an older package.
        /// </summary>
        /// <exception cref="InvalidDataException">The dataset has no package for this Rock, or its newest one needs a newer loader.</exception>
        internal static SampleDataPackageIndexEntry ChooseNewest( IReadOnlyCollection<SampleDataPackageIndexEntry> entries, string dataset, string rockVersion )
        {
            var packages = entries.Where( e => string.Equals( e.Dataset, dataset, StringComparison.OrdinalIgnoreCase ) ).ToList();
            if ( packages.Count == 0 )
            {
                throw new InvalidDataException( $"There is no hosted dataset \"{dataset}\". The datasets are {string.Join( ", ", entries.Select( e => e.Dataset ).Distinct() )}." );
            }

            var major = RockVersionInfo.MajorOf( rockVersion );
            var newest = packages.Where( e => e.RockMajor == major ).OrderByDescending( e => e.Version, Comparer<string>.Create( LoaderVersion.Compare ) ).FirstOrDefault();
            if ( newest == null )
            {
                throw new InvalidDataException( $"There is no hosted {dataset} package for Rock {rockVersion}. There are packages for Rock {string.Join( ", ", packages.Select( e => e.RockMajor ).Distinct().Order() )}." );
            }

            if ( !newest.IsInstallableOn( rockVersion ) )
            {
                throw new InvalidDataException( $"The newest {dataset} package, {newest.Version}, needs loader {newest.MinimumLoaderVersion} or newer, and this is loader {LoaderVersion.Current}. Run the newest loader. If a release just came out, nuget.org can take a few minutes to list its loader, so try again soon." );
            }

            return newest;
        }

        /// <summary>
        /// Downloads a package to a temporary file, checks its size and SHA-256 against the index, and opens it.
        /// The file is gone when this returns, even after a failure.
        /// </summary>
        /// <exception cref="InvalidDataException">The download is not the package the index lists, or this loader cannot read it.</exception>
        public async Task<SampleDataPackage> DownloadAsync( SampleDataPackageIndexEntry entry )
        {
            var address = AddressOf( entry );
            var path = Path.Combine( Path.GetTempPath(), $"rock-sample-data-{Guid.NewGuid():N}.zip" );
            await using var file = new FileStream( path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 81920, FileOptions.DeleteOnClose );
            if ( !await TryDownloadAsync( address, file, entry.Size, PackageTimeLimit ) )
            {
                throw new InvalidDataException( $"The package index lists {address}, but there is no file there." );
            }

            if ( file.Length != entry.Size )
            {
                throw new InvalidDataException( $"The downloaded package is {file.Length:N0} bytes, and the package index says {entry.Size:N0}. The download may be damaged. Try again." );
            }

            file.Position = 0;
            if ( Convert.ToHexStringLower( await SHA256.HashDataAsync( file ) ) != entry.Sha256 )
            {
                throw new InvalidDataException( "The downloaded package does not match its checksum in the package index. The download may be damaged. Try again." );
            }

            file.Position = 0;
            return SampleDataPackage.Open( file );
        }

        /// <summary>
        /// Downloads a file from Spark's package storage into a stream. False when there is no such file.
        /// </summary>
        private async Task<bool> TryDownloadAsync( Uri address, Stream destination, long maxBytes, TimeSpan timeLimit )
        {
            if ( !Folder.IsBaseOf( address ) )
            {
                throw new InvalidDataException( $"{address} is not in Spark's sample data package storage, so it was not downloaded." );
            }

            using var limit = new CancellationTokenSource( timeLimit );
            try
            {
                using var response = await _client.GetAsync( address, HttpCompletionOption.ResponseHeadersRead, limit.Token );
                if ( response.StatusCode == HttpStatusCode.NotFound )
                {
                    return false;
                }

                if ( response.StatusCode != HttpStatusCode.OK )
                {
                    throw new InvalidDataException( $"{address} answered {( int ) response.StatusCode} instead of sending the file." );
                }

                await using var source = await response.Content.ReadAsStreamAsync( limit.Token );
                var buffer = new byte[81920];
                long total = 0;
                int read;
                while ( ( read = await source.ReadAsync( buffer, limit.Token ) ) > 0 )
                {
                    total += read;
                    if ( total > maxBytes )
                    {
                        throw new InvalidDataException( $"{address} is larger than the {maxBytes:N0} bytes expected." );
                    }

                    await destination.WriteAsync( buffer.AsMemory( 0, read ), limit.Token );
                }

                return true;
            }
            catch ( OperationCanceledException ex ) when ( limit.IsCancellationRequested )
            {
                throw new TimeoutException( $"Downloading {address} took longer than {timeLimit.TotalSeconds:N0} seconds.", ex );
            }
            catch ( Exception ex ) when ( ex is HttpRequestException or IOException )
            {
                throw new IOException( $"{address} could not be downloaded. {ex.GetBaseException().Message}", ex );
            }
        }
    }
}
