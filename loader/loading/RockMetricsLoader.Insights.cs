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
using System.Text.RegularExpressions;

using Microsoft.Data.SqlClient;

using RockSampleData.Loader.Database;
using RockSampleData.Loader.Generation;

using static RockSampleData.Loader.Database.RockDatabase;

namespace RockSampleData.Loader.Loading
{
    /*
        11/23/26 - CLAUDE

        Rock's 26 Insights metrics count active people by campus, by age range, gender, connection status, marital
        status, race, ethnicity, record status, and how complete each record is, on the 1st of each month. They read only
        the Person table and two tables beside it, so the loader runs Rock's own SQL for each run, with the people as they
        were then: inside a savepoint it hides the people who had not come yet (decision 347's rule, or born later) by
        marking them deceased, which every Insights query leaves out, and sets each person's age and age bracket to that
        day's. The runs go in date order, each worked out from today's values, and after the last one it rolls back to
        the savepoint. Every other field is today's, since Rock keeps no history of it.

        Reason: Rock's own SQL gives each value, with all its rounding and grouping, and only who was here and how old
        they were come from the loader.
    */

    /// <summary>
    /// Rock's Insights metrics, each run of Rock's own SQL as of that run.
    /// </summary>
    internal sealed partial class RockMetricsLoader
    {
        private const string AsOfSavepoint = "RockMetricsAsOf";

        private static readonly Guid SqlSourceGuid = new Guid( "6A1E1A1B-A636-4E12-B90C-D7FD1BDAE764" );

        /// <summary>
        /// The clock in Rock's metric SQL: Rock's own RockGetDate function, or SQL Server's GETDATE.
        /// </summary>
        private static readonly Regex Clock = new Regex( @"(?:\[?dbo\]?\s*\.\s*)?\[?RockGetDate\]?\s*\(\s*\)|\bGETDATE\s*\(\s*\)", RegexOptions.IgnoreCase );

        /// <summary>
        /// Works out every Insights metric's values. Returns the metrics.
        /// </summary>
        private List<RockMetric> LoadInsights()
        {
            var months = _configuration.Insights.Months;
            var metrics = _db.Query( $@"
SELECT DISTINCT [m].[Guid]
FROM [Metric] AS [m]
INNER JOIN [MetricCategory] AS [mc] ON [mc].[MetricId] = [m].[Id]
INNER JOIN [Category] AS [c] ON [c].[Id] = [mc].[CategoryId]
WHERE [m].[SourceValueTypeId] = ( SELECT [Id] FROM [DefinedValue] WHERE [Guid] = @SqlSource ) AND [m].[ScheduleId] IS NOT NULL
    AND [c].[Guid] IN ( {string.Join( ", ", _configuration.Insights.Categories.Select( ( _, i ) => $"@Category{i}" ) )} )",
                _configuration.Insights.Categories.Select( ( g, i ) => P( $"@Category{i}", g ) ).Append( P( "@SqlSource", SqlSourceGuid ) ).ToArray() )
                .Select( r => ( Guid ) r["Guid"] )
                .OrderBy( g => g )
                .Select( g => Read( g, $"insights-{g.ToString().ToLowerInvariant()}", schedule => schedule.Runs( _installed.AddMonths( -months ), _installed ) ) )
                .Where( m => m != null && !string.IsNullOrWhiteSpace( m.SourceSql ) )
                .ToList();

            _db.Execute( "CREATE TABLE #RockMetricsFamily ( [GroupId] INT NOT NULL PRIMARY KEY, [At] DATETIME NULL );" );
            _db.Execute( "INSERT INTO #RockMetricsFamily ( [GroupId], [At] )" + FamilyArrivals.Sql, FamilyArrivals.Parameters() );

            // Each piece is timed and added up over the runs. Timing only reads the clock.
            var asOf = Stopwatch.StartNew();
            KeepPeopleToday( _db );
            _db.Save( AsOfSavepoint );
            var indexColumns = CreateInsightsIndex( _db );
            asOf.Stop();

            var rockSql = new Stopwatch();
            var runs = 0;
            foreach ( var run in metrics.SelectMany( m => m.Runs ).Distinct().OrderBy( r => r ) )
            {
                runs++;
                asOf.Start();
                SetPeopleAsOf( _db, run );
                asOf.Stop();

                rockSql.Start();
                foreach ( var metric in metrics.Where( m => m.Runs.Contains( run ) ) )
                {
                    var random = new SeededRandom( $"{_seed}:rock-metric-runs:{metric.Key}:{run:yyyyMMddHHmm}" );
                    var saved = SavedAfter( run, random );
                    metric.Values.AddRange( RunRockSql( _db, metric.SourceSql, run ).Select( r => new MetricValueRow( run, saved, Stored( r.Value ), r.Entities ) ) );
                }

                rockSql.Stop();
            }

            // Rolling back to the savepoint puts every person back as they are today, and takes the index away.
            var rollback = Stopwatch.StartNew();
            _db.RollbackTo( AsOfSavepoint );
            _db.Execute( "DROP TABLE #RockMetricsToday; DROP TABLE #RockMetricsFamily;" );
            rollback.Stop();

            _db.Log.Write( $"  Insights runs: {runs:N0} of {metrics.Count:N0} metrics{( indexColumns == 0 ? string.Empty : $", with a working index of {indexColumns} columns on Person" )}" );
            _db.Log.WritePart( "Insights: set people as of each run", asOf.ElapsedMilliseconds );
            _db.Log.WritePart( "Insights: Rock's SQL", rockSql.ElapsedMilliseconds );
            _db.Log.WritePart( "Insights: roll back", rollback.ElapsedMilliseconds );
            return metrics;
        }

        /// <summary>
        /// Keeps each person's values as they are today in #RockMetricsToday, with their family's arrival from
        /// #RockMetricsFamily (<see cref="FamilyArrivals.Sql"/>), so <see cref="SetPeopleAsOf"/> works out each run's
        /// values from today's, never from an earlier run's.
        /// </summary>
        internal static void KeepPeopleToday( RockDatabase db )
        {
            db.Execute( @"
SELECT [p].[Id], [p].[IsDeceased], [p].[Age], [p].[AgeBracket], [p].[BirthDate], [f].[At]
INTO #RockMetricsToday
FROM [Person] AS [p]
LEFT JOIN #RockMetricsFamily AS [f] ON [f].[GroupId] = [p].[PrimaryFamilyId];
ALTER TABLE #RockMetricsToday ADD PRIMARY KEY ( [Id] );" );
        }

        /*
            11/25/26 - CLAUDE

            Rock's Insights SQL keeps its filter values in local variables, so SQL Server guesses that about a seventh of
            the people match, when nearly all do. It then joins four of Person's indexes with hash tables sized for the
            guess, and they spill to tempdb: the 26 queries took about 2 seconds a run, about 25 seconds for 12 runs. One
            index that covers what the queries read lets each read Person in one pass, about 0.4 seconds a run. The
            index lives only inside the load's transaction: the savepoint taken before it is rolled back after the last
            run, which removes it. Plans change and results do not: every run's rows, in order, hash the same with and
            without it.

            Reason: Insights took about 32 of Full 7's seconds, and a church's database must end as Rock left it.
        */

        /// <summary>
        /// The columns of Person that Rock's Insights SQL filters on.
        /// </summary>
        private static readonly string[] InsightsIndexKeys = { "RecordTypeValueId", "RecordStatusValueId", "IsDeceased" };

        /// <summary>
        /// The other columns of Person that Rock's Insights SQL reads.
        /// </summary>
        private static readonly string[] InsightsIndexIncludes = { "PrimaryCampusId", "Guid", "AgeBracket", "Age", "MaritalStatusValueId", "RaceValueId", "Gender",
            "EthnicityValueId", "ConnectionStatusValueId", "Email", "PrimaryFamilyId", "PhotoId", "IsEmailActive", "BirthDate" };

        /// <summary>
        /// Creates the working index on Person for the Insights runs, with the columns this Rock has. Call it inside the
        /// savepoint the runs roll back to. Returns how many columns it covers, or 0 when this Rock lacks a key column.
        /// </summary>
        private static int CreateInsightsIndex( RockDatabase db )
        {
            var columns = db.Query( "SELECT [name] FROM sys.columns WHERE [object_id] = OBJECT_ID( 'Person' )" ).Select( r => ( string ) r["name"] ).ToHashSet( StringComparer.OrdinalIgnoreCase );
            if ( !InsightsIndexKeys.All( columns.Contains ) )
            {
                return 0;
            }

            var includes = InsightsIndexIncludes.Where( columns.Contains ).ToList();
            db.Execute( $"CREATE NONCLUSTERED INDEX [IX_RockSampleData_Insights] ON [Person] ( {string.Join( ", ", InsightsIndexKeys.Select( c => $"[{c}]" ) )} ) INCLUDE ( {string.Join( ", ", includes.Select( c => $"[{c}]" ) )} );" );
            return InsightsIndexKeys.Length + includes.Count;
        }

        /// <summary>
        /// Sets the Person table as it was on a run's day, from each person's values today in #RockMetricsToday: people
        /// whose family had not come yet, or who were not born yet, are marked deceased, and the age and age bracket of
        /// everyone born by then are that day's. Only rows whose values change are written, so runs in date order touch
        /// few rows. Call it inside the savepoint the runs roll back to.
        /// </summary>
        internal static void SetPeopleAsOf( RockDatabase db, DateTime run )
        {
            db.Execute( @"
UPDATE [p] SET [IsDeceased] = [x].[IsDeceased], [Age] = [x].[Age], [AgeBracket] = [x].[AgeBracket]
FROM [Person] AS [p]
INNER JOIN #RockMetricsToday AS [t] ON [t].[Id] = [p].[Id]
CROSS APPLY ( SELECT CASE WHEN [t].[BirthDate] IS NOT NULL AND [t].[BirthDate] <= @Day
    THEN DATEDIFF( year, [t].[BirthDate], @Day ) - CASE WHEN DATEADD( year, DATEDIFF( year, [t].[BirthDate], @Day ), [t].[BirthDate] ) > @Day THEN 1 ELSE 0 END END AS [AgeOn] ) AS [a]
CROSS APPLY ( SELECT
    CASE WHEN [t].[IsDeceased] = 0 AND ( CAST( [t].[At] AS date ) > @Day OR [t].[BirthDate] > @Day ) THEN CAST( 1 AS bit ) ELSE [t].[IsDeceased] END AS [IsDeceased],
    CASE WHEN [a].[AgeOn] IS NULL THEN [t].[Age] ELSE [a].[AgeOn] END AS [Age],
    CASE WHEN [a].[AgeOn] IS NULL THEN [t].[AgeBracket] WHEN [a].[AgeOn] < 6 THEN 1 WHEN [a].[AgeOn] < 13 THEN 2 WHEN [a].[AgeOn] < 18 THEN 3 WHEN [a].[AgeOn] < 25 THEN 4
        WHEN [a].[AgeOn] < 35 THEN 5 WHEN [a].[AgeOn] < 45 THEN 6 WHEN [a].[AgeOn] < 55 THEN 7 WHEN [a].[AgeOn] < 65 THEN 8 ELSE 9 END AS [AgeBracket] ) AS [x]
WHERE [p].[IsDeceased] <> [x].[IsDeceased] OR ISNULL( [p].[Age], -1 ) <> ISNULL( [x].[Age], -1 ) OR ISNULL( [p].[AgeBracket], -1 ) <> ISNULL( [x].[AgeBracket], -1 );", P( "@Day", run.Date ) );
        }

        /// <summary>
        /// Runs a metric's own SQL as Rock's job reads it, with Rock's clock set to the run: the first column is the value,
        /// zero when null, and each later column is the entity of the next partition.
        /// </summary>
        internal static List<(decimal Value, int?[] Entities)> RunRockSql( RockDatabase db, string sql, DateTime run )
        {
            var rows = new List<(decimal, int?[])>();
            using var command = db.CreateCommand( Clock.Replace( sql, "@RockSampleDataRunTime" ), new SqlParameter( "@RockSampleDataRunTime", run ) );
            using var reader = command.ExecuteReader();
            while ( reader.Read() )
            {
                var value = reader.IsDBNull( 0 ) ? 0m : Convert.ToDecimal( reader.GetValue( 0 ) );
                var entities = Enumerable.Range( 1, reader.FieldCount - 1 ).Select( i => reader.GetValue( i ) as int? ).ToArray();
                rows.Add( (value, entities) );
            }

            return rows;
        }
    }
}
