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

using System.Xml.Linq;

using RockSampleData.Loader;
using RockSampleData.Loader.Packages;

namespace RockSampleData.Builder
{
    /// <summary>
    /// Reads which Rock a package is for from a Rock checkout: the version in Directory.Build.props,
    /// whose first number is the major release the package serves (decision 52), and the
    /// checkout's commit (decision D-nomigration-1).
    /// </summary>
    internal static class RockCheckout
    {
        /// <summary>
        /// Reads the Rock version and commit from a checkout. Either can be given instead,
        /// and a given value wins. Throws when a value is missing and no checkout supplies it.
        /// </summary>
        public static PackageRock Read( string checkoutPath, string version, string commit )
        {
            if ( !string.IsNullOrEmpty( checkoutPath ) )
            {
                version ??= ReadVersion( checkoutPath );
                commit ??= ReadCommit( checkoutPath );
            }

            if ( string.IsNullOrEmpty( version ) || string.IsNullOrEmpty( commit ) )
            {
                throw new InvalidOperationException( "A package must say which Rock it is for. Pass --rock <Rock checkout> (or set ROCK_PATH), or both --rock-version and --rock-commit." );
            }

            var major = RockVersionInfo.MajorOf( version )
                ?? throw new InvalidOperationException( $"The Rock version {version} does not start with a major release number, such as 21 in 21.0.2." );
            return new PackageRock { Major = major, Version = version, Commit = commit };
        }

        /// <summary>
        /// The Version property in the checkout's Directory.Build.props, for example "21.0.1".
        /// </summary>
        private static string ReadVersion( string checkoutPath )
        {
            var props = Path.Combine( checkoutPath, "Directory.Build.props" );
            if ( !File.Exists( props ) )
            {
                throw new FileNotFoundException( "The Rock checkout has no Directory.Build.props to read the version from. Pass --rock-version.", props );
            }

            // The props file may use the MSBuild namespace, so match the element by its local name.
            return XDocument.Load( props ).Descendants().FirstOrDefault( e => e.Name.LocalName == "Version" )?.Value.Trim()
                ?? throw new InvalidOperationException( $"{props} has no Version. Pass --rock-version." );
        }

        /// <summary>
        /// The checkout's full commit hash. Building Rock changes some of its tracked files, such as
        /// package-lock.json, so only the commit is read, not whether the tree is modified.
        /// </summary>
        private static string ReadCommit( string checkoutPath )
        {
            var commit = PackageWriter.RunGit( checkoutPath, "rev-parse HEAD" )?.Trim();
            return string.IsNullOrEmpty( commit )
                ? throw new InvalidOperationException( $"Git could not read the commit of the Rock checkout {checkoutPath}. Pass --rock-commit." )
                : commit;
        }
    }
}
