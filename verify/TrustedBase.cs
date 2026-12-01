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

using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace RockSampleData.Verify
{
    /*
        12/01/26 - CLAUDE

        The base is trusted by the stamp verify writes on it as the last step of making it: the Rock
        version, the Rock checkout's commit, and the schema hash. Nothing here reads Rock's migration
        tables or migration Ids. A base with no commit stamp was made by an older verify, or its build
        did not finish, so verify rebuilds it once.

        Reason: Rock is moving to a SQL migration runner, and its migration tables are Rock's to change
        (decision D-nomigration-1). The commit names the exact Rock code, which is what the migration and
        hotfix lists stood in for.
    */

    /// <summary>
    /// The trusted base: an empty Rock database made from one Rock release by Rock's own installer, and
    /// nothing else. Every other check runs on a copy of it, so a finding is about our data, not a stale
    /// or dirty database.
    /// </summary>
    internal static class TrustedBase
    {
        private const string VersionProperty = "RockSampleVerify.RockVersion";

        private const string CommitProperty = "RockSampleVerify.RockCommit";

        private const string SchemaHashProperty = "RockSampleVerify.SchemaHash";

        /// <summary>
        /// What the base was, recorded in every receipt.
        /// </summary>
        internal sealed class Certificate
        {
            public string Database { get; set; }

            public string RockVersion { get; set; }

            public string RockCommit { get; set; }

            /// <summary>
            /// SHA-256 of every column in the database (table, column, type, length, nullability), in order.
            /// Two bases with the same hash have the same schema.
            /// </summary>
            public string SchemaHash { get; set; }

            public int ExceptionLogRows { get; set; }
        }

        /// <summary>
        /// Checks that a database is a trusted base for this Rock: verify made it from this checkout's Rock version and
        /// commit, its schema has not changed since, Rock's start-up steps, one-time update jobs, and post-install job
        /// have run, and it has no sample data and an empty Exception Log.
        /// </summary>
        public static (CheckResult Result, Certificate Certificate) Certify( SqlServer sql, string database, RockRelease rock )
        {
            var problems = new List<string>();
            if ( !sql.Exists( database ) )
            {
                problems.Add( $"{database} does not exist." );
                return (CheckResult.From( "trusted-base", $"No trusted base for Rock {rock.Version}", problems ), null);
            }

            var stamp = sql.Query( database, "SELECT [name], CAST( [value] AS NVARCHAR(200) ) AS [value] FROM sys.extended_properties WHERE [class] = 0" )
                .ToDictionary( r => ( string ) r["name"], r => r["value"] as string, StringComparer.Ordinal );
            var stampedVersion = stamp.GetValueOrDefault( VersionProperty );
            var stampedCommit = stamp.GetValueOrDefault( CommitProperty );
            var stampedSchemaHash = stamp.GetValueOrDefault( SchemaHashProperty );
            var schemaHash = SchemaHash( sql, database );
            if ( stampedVersion != rock.Version )
            {
                problems.Add( $"It was made from Rock {stampedVersion ?? "(unknown)"}, not {rock.Version}." );
            }

            if ( stampedCommit == null )
            {
                problems.Add( "It has no commit stamp: an older verify made it, or its build did not finish." );
            }
            else
            {
                if ( stampedCommit != rock.Commit )
                {
                    problems.Add( $"It was made from Rock commit {stampedCommit}, not this checkout's {rock.Commit}." );
                }

                if ( stampedSchemaHash != schemaHash )
                {
                    problems.Add( $"Its schema changed after verify made it: the schema hash is {schemaHash}, not the {stampedSchemaHash ?? "(none)"} verify stamped." );
                }
            }

            var sampleRows = Convert.ToInt32( sql.Scalar( database, @"
SELECT ( SELECT COUNT(*) FROM [Person] WHERE [ForeignKey] LIKE 'SampleData:%' )
    + ( SELECT COUNT(*) FROM [Group] WHERE [ForeignKey] LIKE 'SampleData:%' )
    + ( SELECT COUNT(*) FROM [FinancialTransaction] WHERE [ForeignKey] LIKE 'SampleData:%' )" ) );
            if ( sampleRows > 0 )
            {
                problems.Add( $"It already holds {sampleRows:N0} sample data rows." );
            }

            if ( sql.Scalar( database, "SELECT OBJECT_ID( 'dbo.RockGetDate' )" ) == null )
            {
                problems.Add( "Rock's start-up steps have not run on it (it has no RockGetDate function)." );
            }
            else if ( Convert.ToInt32( sql.Scalar( database, "SELECT COUNT(*) FROM [AnalyticsSourceDate]" ) ) == 0 )
            {
                problems.Add( "Rock's post-install job has not run on it (AnalyticsSourceDate is empty)." );
            }
            else if ( Convert.ToInt32( sql.Scalar( database, "SELECT COUNT(*) FROM [AnalyticsSourcePostalCode]" ) ) == 0 )
            {
                problems.Add( "Rock's post-install job did not find its census data (AnalyticsSourcePostalCode is empty)." );
            }

            // A new install runs Rock's one-time update jobs on its first evening, and each deletes itself (decision 170).
            var waitingJobs = Convert.ToInt32( sql.Scalar( database, "SELECT COUNT(*) FROM [ServiceJob] WHERE [Class] LIKE 'Rock.Jobs.Post%' AND [Class] <> 'Rock.Jobs.PostInstallDataMigrations'" ) );
            if ( waitingJobs > 0 )
            {
                problems.Add( $"Rock's one-time update jobs have not run on it ({waitingJobs:N0} are waiting), so it still has WebForms blocks that a Rock that has run a night has swapped for Obsidian ones." );
            }

            var exceptions = Convert.ToInt32( sql.Scalar( database, "SELECT COUNT(*) FROM [ExceptionLog]" ) );
            if ( exceptions > 0 )
            {
                problems.Add( $"Its Exception Log has {exceptions:N0} rows. A base made only by Rock's installer has none." );
            }

            var certificate = new Certificate
            {
                Database = database,
                RockVersion = rock.Version,
                RockCommit = rock.Commit,
                SchemaHash = schemaHash,
                ExceptionLogRows = exceptions
            };

            var summary = problems.Count == 0
                ? $"{database} was made by verify from Rock {rock.Version} at commit {rock.Commit}, its schema is unchanged, and it has no sample data and no exceptions"
                : $"{database} is not a trusted base for Rock {rock.Version}";
            return (CheckResult.From( "trusted-base", summary, problems, new List<string> { $"Schema hash {certificate.SchemaHash}" } ), certificate);
        }

        /// <summary>
        /// Makes the base from nothing: an empty database, Rock's installer run by EF's own tool (the way Rock's
        /// developers run Update-Database), then Rock's own start-up steps and first-night jobs, and last the stamp:
        /// the Rock version, the checkout's commit, and the schema hash. About 10 minutes.
        /// </summary>
        public static void Create( SqlServer sql, string database, RockRelease rock )
        {
            Console.WriteLine( $"Creating the trusted base {database} from Rock {rock.Version} at commit {rock.Commit}. This takes about 10 minutes." );
            sql.Drop( database );
            sql.Execute( "master", $"CREATE DATABASE [{database}];" );

            var work = Directory.CreateTempSubdirectory( "rock-sample-data-verify-" );
            try
            {
                var config = Path.Combine( work.FullName, "web.config" );
                rock.WriteWebConfig( sql.RockConnectionString( database ), config );

                var start = new ProcessStartInfo( rock.FindEf6() )
                {
                    WorkingDirectory = rock.BinPath,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                foreach ( var argument in new[]
                {
                    "database", "update",
                    "--assembly", Path.Combine( rock.BinPath, "Rock.Migrations.dll" ),
                    "--migrations-config", "Rock.Migrations.Configuration",
                    "--config", config,
                    "--connection-string-name", "RockContext",
                    "--project-dir", rock.BinPath,
                    "--data-dir", Path.Combine( rock.CheckoutPath, "RockWeb", "App_Data" )
                } )
                {
                    start.ArgumentList.Add( argument );
                }

                using var process = Process.Start( start );
                var applied = 0;
                process.OutputDataReceived += ( _, e ) =>
                {
                    if ( e.Data?.StartsWith( "Applying explicit migration" ) == true && ++applied % 100 == 0 )
                    {
                        Console.WriteLine( $"  {applied} migrations applied" );
                    }
                };
                var errors = new StringBuilder();
                process.ErrorDataReceived += ( _, e ) => errors.AppendLine( e.Data );
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();
                process.WaitForExit();
                if ( process.ExitCode != 0 )
                {
                    throw new InvalidOperationException( $"Rock's migrations failed on {database}: {errors.ToString().Trim()}" );
                }
            }
            finally
            {
                work.Delete( true );
            }

            // A real install has also started once: hotfix migrations, the RockGetDate function, and the attribute value views.
            // It has also run its one-time post-install job, the first night.
            Console.WriteLine( "  Running Rock's start-up steps" );
            Console.WriteLine( $"  {RockRunner.Run( rock, sql, database, "startup" ).Trim()}" );

            // The stamp goes on last, in one batch, so only a base whose every step finished has one. Certify trusts the
            // base by it: the Rock it was made from, and the schema it had then.
            sql.Execute( database, $@"
EXEC sys.sp_addextendedproperty @name = N'{VersionProperty}', @value = N'{Quote( rock.Version )}';
EXEC sys.sp_addextendedproperty @name = N'{CommitProperty}', @value = N'{Quote( rock.Commit )}';
EXEC sys.sp_addextendedproperty @name = N'{SchemaHashProperty}', @value = N'{SchemaHash( sql, database )}';" );
        }

        private static string Quote( string value ) => value.Replace( "'", "''" );

        private static string SchemaHash( SqlServer sql, string database )
        {
            var lines = sql.Query( database, @"
SELECT [TABLE_NAME], [COLUMN_NAME], [DATA_TYPE], [CHARACTER_MAXIMUM_LENGTH], [NUMERIC_PRECISION], [NUMERIC_SCALE], [IS_NULLABLE]
FROM [INFORMATION_SCHEMA].[COLUMNS]
WHERE [TABLE_SCHEMA] = 'dbo'
ORDER BY [TABLE_NAME], [COLUMN_NAME]" )
                .Select( r => string.Join( "|", r.Values.Select( v => v?.ToString() ?? string.Empty ) ) );
            var bytes = SHA256.HashData( Encoding.UTF8.GetBytes( string.Join( "\n", lines ) ) );
            return Convert.ToHexString( bytes ).ToLowerInvariant();
        }
    }
}
