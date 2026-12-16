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

using Microsoft.Data.SqlClient;

using RockSampleData.Loader;

namespace RockSampleData.LoaderCli
{
    /// <summary>
    /// The folder of an installed Rock site: where a load finds its Rock version, keys, and connection string
    /// (decision D-clilatest-2). Messages name files, never the connection string or a key.
    /// </summary>
    internal sealed class RockSite
    {
        private const string ConnectionStringName = "RockContext";

        private readonly string _folder;

        /// <exception cref="ArgumentException">The folder has no web.config.</exception>
        public RockSite( string folder )
        {
            _folder = Path.GetFullPath( folder );
            WebConfigPath = Path.Combine( _folder, "web.config" );
            if ( !File.Exists( WebConfigPath ) )
            {
                throw new ArgumentException( $"There is no Rock site at {_folder}: it has no web.config." );
            }
        }

        /// <summary>
        /// The site's web.config, which holds its PasswordKey and DataEncryptionKey.
        /// </summary>
        public string WebConfigPath { get; }

        /// <summary>
        /// Reads the site's Rock version, for example "21.0.2", from its bin\Rock.Version.dll.
        /// </summary>
        public string ReadRockVersion() => RockVersionInfo.Read( Path.Combine( _folder, "bin", $"{RockVersionInfo.AssemblyName}.dll" ) );

        /// <summary>
        /// Reads the site's RockContext connection string from web.config, or from the file its connectionStrings
        /// section names in configSource, which is web.ConnectionStrings.config in a Rock install.
        /// </summary>
        /// <exception cref="InvalidDataException">There is no RockContext connection string.</exception>
        public string ReadConnectionString()
        {
            var path = WebConfigPath;
            var section = XDocument.Load( path ).Root.Element( "connectionStrings" );
            if ( section?.Attribute( "configSource" ) is { } source )
            {
                path = Path.Combine( _folder, source.Value );
                section = XDocument.Load( path ).Root;
            }

            var connectionString = section?.Elements( "add" ).FirstOrDefault( e => ( string ) e.Attribute( "name" ) == ConnectionStringName )?.Attribute( "connectionString" )?.Value;
            if ( string.IsNullOrWhiteSpace( connectionString ) )
            {
                throw new InvalidDataException( $"{path} has no {ConnectionStringName} connection string. Give one with --connection." );
            }

            // Rock connects with System.Data.SqlClient, which does not need a trusted certificate. The loader's
            // Microsoft.Data.SqlClient does by default, so it is turned off here, as Rock's installer block does.
            return new SqlConnectionStringBuilder( connectionString ) { TrustServerCertificate = true }.ConnectionString;
        }
    }
}
