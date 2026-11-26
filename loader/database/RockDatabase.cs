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

using System.Data;

using Microsoft.Data.SqlClient;

namespace RockSampleData.Loader.Database
{
    /// <summary>
    /// A thin wrapper over one SQL connection and transaction to a Rock database.
    /// Every command runs inside the same transaction, so a failed load leaves no partial data.
    /// </summary>
    internal sealed class RockDatabase : IDisposable
    {
        private readonly SqlConnection _connection;
        private SqlTransaction _transaction;

        /// <summary>
        /// Opens a connection to the Rock database.
        /// </summary>
        public RockDatabase( string connectionString )
        {
            _connection = new SqlConnection( connectionString );
            _connection.Open();
        }

        /// <summary>
        /// Starts the transaction that every later command joins.
        /// </summary>
        public void BeginTransaction()
        {
            _transaction = _connection.BeginTransaction();
        }

        /*
            11/25/26 - CLAUDE

            Bulk email plans its sends in code on one core, then copies each chunk of rows, and while it copies, the
            planning waits, and while it plans, the server waits. A copy can run in the background instead, on the same
            connection and transaction, while the loading thread plans the next chunk. Only one thing may use a
            connection at a time, so every call from the loading thread first waits for the background work to finish.
            No caller has to know: code that reads or writes the database after handing off a copy just waits for it.
            The copies run in the same order with the same rows, so the data is the same. An error in the background
            work is thrown by the loading thread's next call, and the load rolls back as usual.

            Reason: Overlap planning in code with copying, without changing the rows.
        */

        private Task _background = Task.CompletedTask;

        /// <summary>
        /// True on the thread that runs background work, which may use the connection while it runs.
        /// </summary>
        private static readonly AsyncLocal<bool> IsBackgroundThread = new AsyncLocal<bool>();

        /// <summary>
        /// Runs work on this connection in the background, after any background work already running. The loading
        /// thread's next call to this database waits for it first, and throws its error, if any.
        /// </summary>
        public void RunInBackground( Action work )
        {
            WaitForBackground();
            _backgroundStep = Log.CurrentStep;
            _background = Task.Run( () =>
            {
                IsBackgroundThread.Value = true;
                work();
            } );
        }

        /// <summary>
        /// Waits for the background work, if any, and throws its error. Does nothing on the background thread itself.
        /// </summary>
        public void WaitForBackground()
        {
            if ( IsBackgroundThread.Value )
            {
                return;
            }

            var task = _background;
            if ( task.IsCompleted && !task.IsFaulted )
            {
                return;
            }

            _background = Task.CompletedTask;
            var timer = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                task.GetAwaiter().GetResult();
            }
            finally
            {
                BackgroundWaitMilliseconds += timer.ElapsedMilliseconds;
            }
        }

        /// <summary>
        /// The wall-clock milliseconds the loading thread has spent waiting for background work.
        /// </summary>
        public long BackgroundWaitMilliseconds { get; private set; }

        /// <summary>
        /// The step that handed off the background work, for its timings. The step can end while the work runs.
        /// </summary>
        private string _backgroundStep;

        private string TimingStep => IsBackgroundThread.Value ? _backgroundStep : Log.CurrentStep;

        /*
            10/21/26 - CLAUDE

            Two loads started at once could both find a database with no people and both load. An
            exclusive application lock owned by the transaction makes the second load fail at once,
            from any web server. An in-process lock could not do that in a web farm. The lock ends
            with the transaction. sp_getapplock runs as a stored procedure command, so the
            write recorder does not list it among the Rock procedures the load runs.

            Reason: The fresh-database guard must hold when two people press Load together.
        */

        /// <summary>
        /// Takes the exclusive sample data load lock for the open transaction. Returns false when another load holds it.
        /// </summary>
        public bool TryLockLoad()
        {
            WaitForBackground();
            using var command = new SqlCommand( "sp_getapplock", _connection, _transaction ) { CommandType = CommandType.StoredProcedure };
            command.Parameters.AddWithValue( "@Resource", "RockSampleData.Loader" );
            command.Parameters.AddWithValue( "@LockMode", "Exclusive" );
            command.Parameters.AddWithValue( "@LockOwner", "Transaction" );
            command.Parameters.AddWithValue( "@LockTimeout", 0 );
            var result = command.Parameters.Add( "@Result", SqlDbType.Int );
            result.Direction = ParameterDirection.ReturnValue;
            command.ExecuteNonQuery();
            return ( int ) result.Value >= 0;
        }

        /// <summary>
        /// Marks a point in the transaction that <see cref="RollbackTo"/> can return to, keeping the transaction open.
        /// </summary>
        public void Save( string name )
        {
            WaitForBackground();
            _transaction.Save( name );
        }

        /// <summary>
        /// Undoes every change since <see cref="Save"/> marked the point. The transaction stays open.
        /// </summary>
        public void RollbackTo( string name )
        {
            WaitForBackground();
            _transaction.Rollback( name );
        }

        /// <summary>
        /// Commits the transaction.
        /// </summary>
        public void Commit()
        {
            WaitForBackground();
            _transaction.Commit();
            _transaction = null;
        }

        /*
            11/17/26 - CLAUDE

            SqlClient gives SqlTransaction.Rollback only the connect timeout, 15 seconds by default,
            not the command timeout. A dry run that wrote a lot could time out rolling back on a busy
            server, and the catch's second rollback then threw "This SqlTransaction has completed",
            which hid the timeout. So the rollback is a command with the timeout every other command
            has. It runs only while the transaction is still open: SqlClient drops a completed
            transaction's connection, and @@TRANCOUNT is 0 once SQL Server has ended it.

            Reason: A failed load must show what went wrong, not its rollback's error (decision 278).
        */

        /// <summary>
        /// Rolls back the transaction while it is still open, with the same timeout as every other command.
        /// Does nothing when there is no transaction, or when SQL Server or an earlier rollback has ended it.
        /// </summary>
        public void Rollback()
        {
            // A rollback must still run when the background work failed, so its error is left to the load's own.
            try
            {
                WaitForBackground();
            }
            catch
            {
            }

            var transaction = _transaction;
            _transaction = null;
            if ( transaction == null )
            {
                return;
            }

            try
            {
                if ( transaction.Connection != null && _connection.State == ConnectionState.Open )
                {
                    using var command = new SqlCommand( "IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION", _connection, transaction ) { CommandTimeout = CommandTimeoutSeconds };
                    command.ExecuteNonQuery();
                }
            }
            finally
            {
                transaction.Dispose();
            }
        }

        /// <summary>
        /// How long one command, bulk copy, or rollback may run, in seconds.
        /// </summary>
        private const int CommandTimeoutSeconds = 600;

        /// <summary>
        /// Creates a SQL parameter, turning null into DBNull.
        /// </summary>
        public static SqlParameter P( string name, object value )
        {
            return new SqlParameter( name, value ?? DBNull.Value );
        }

        /// <summary>
        /// Today's date on the database server (SQL Server's GETDATE). Rock Cleanup computes ages and
        /// daily counts from this clock, so a load anchored to it agrees with Rock's own repairs, even
        /// when the server keeps a different time zone from the machine running the load.
        /// </summary>
        public DateTime ServerToday()
        {
            return ( DateTime ) Scalar( "SELECT CAST( GETDATE() AS date )" );
        }

        /// <summary>
        /// Runs a command and returns the first column of the first row.
        /// </summary>
        public object Scalar( string sql, params SqlParameter[] parameters )
        {
            using var command = CreateCommand( sql, parameters );
            var result = command.ExecuteScalar();
            return result == DBNull.Value ? null : result;
        }

        /// <summary>
        /// Runs a command and returns the number of rows affected.
        /// </summary>
        public int Execute( string sql, params SqlParameter[] parameters )
        {
            using var command = CreateCommand( sql, parameters );
            return command.ExecuteNonQuery();
        }

        /// <summary>
        /// Runs a query and returns every row as a dictionary of column name to value.
        /// </summary>
        public List<Dictionary<string, object>> Query( string sql, params SqlParameter[] parameters )
        {
            var rows = new List<Dictionary<string, object>>();
            using var command = CreateCommand( sql, parameters );
            using var reader = command.ExecuteReader();
            while ( reader.Read() )
            {
                var row = new Dictionary<string, object>( StringComparer.OrdinalIgnoreCase );
                for ( var i = 0; i < reader.FieldCount; i++ )
                {
                    row[reader.GetName( i )] = reader.IsDBNull( i ) ? null : reader.GetValue( i );
                }

                rows.Add( row );
            }

            return rows;
        }

        /// <summary>
        /// Returns the Id of the row with the given Guid, or null when there is none.
        /// The table name is never user input; it always comes from code.
        /// </summary>
        public int? IdByGuid( string table, Guid guid )
        {
            var id = Scalar( $"SELECT [Id] FROM [{table}] WHERE [Guid] = @Guid", P( "@Guid", guid ) );
            return id == null ? null : Convert.ToInt32( id );
        }

        /// <summary>
        /// Returns the Id of the row with the given Guid, or throws when it is missing.
        /// </summary>
        public int RequireIdByGuid( string table, Guid guid )
        {
            return IdByGuid( table, guid ) ?? throw new InvalidOperationException( $"{table} with Guid {guid} was not found." );
        }

        /// <summary>
        /// Bulk-copies a table of rows into a Rock table inside the transaction.
        /// </summary>
        public void BulkInsert( string table, DataTable rows, bool keepIdentity )
        {
            WaitForBackground();

            // Table locks are safe here: the load is one transaction on a fresh database, and they let SQL Server log less.
            var options = SqlBulkCopyOptions.CheckConstraints | SqlBulkCopyOptions.TableLock | ( keepIdentity ? SqlBulkCopyOptions.KeepIdentity : SqlBulkCopyOptions.Default );
            using var bulk = new SqlBulkCopy( _connection, options, _transaction )
            {
                DestinationTableName = $"[{table}]",
                BatchSize = 0,
                BulkCopyTimeout = CommandTimeoutSeconds
            };

            foreach ( DataColumn column in rows.Columns )
            {
                bulk.ColumnMappings.Add( column.ColumnName, column.ColumnName );
            }

            Recorder?.RecordBulk( table, rows.Columns.Cast<DataColumn>().Select( c => c.ColumnName ) );

            var timer = System.Diagnostics.Stopwatch.StartNew();
            if ( rows.Rows.Count >= LargeLoadRows && !table.StartsWith( "#" ) && !_disabledIndexes.ContainsKey( table ) )
            {
                _disabledIndexes[table] = DisableNonclusteredIndexes( table );
            }

            bulk.WriteToServer( rows );
            Timings.Add( new LoadTiming( LoadTimingKind.BulkCopy, table, TimingStep, timer.ElapsedMilliseconds, rows.Rows.Count ) );

            if ( !_deferredRebuilds.ContainsKey( table ) )
            {
                RebuildDisabledIndexes( table );
            }
        }

        /*
            10/28/26 - CLAUDE

            A deferral is counted, so deferrals nest. The Communications step defers the
            email tables for the whole step, and each email writer inside it defers them too.
            A writer's rebuild then only ends its own deferral, and the indexes are rebuilt
            once, when the step ends its deferral. Before, each writer rebuilt them, and texts
            and push rebuilt them after their own copies: 3 or 4 rebuilds of tables that
            already held 1.3 to 1.9 million rows, about 118 of Full 7's 238 seconds.

            Reason: Rebuild each large table's indexes once per step, not once per writer.
        */

        /// <summary>
        /// Leaves a table's nonclustered indexes off after a large copy, so a later copy into the same table
        /// does not rebuild them again. Deferrals nest: each call needs a matching <see cref="RebuildDeferredIndexes"/>,
        /// and the indexes are rebuilt when the last one ends. Rebuild before anything reads the table.
        /// </summary>
        public void DeferIndexRebuild( string table )
        {
            WaitForBackground();
            _deferredRebuilds[table] = _deferredRebuilds.TryGetValue( table, out var count ) ? count + 1 : 1;
        }

        /// <summary>
        /// Ends one deferral of each table, and rebuilds the indexes of each table that no deferral holds any more.
        /// </summary>
        public void RebuildDeferredIndexes( params string[] tables )
        {
            WaitForBackground();
            foreach ( var table in tables )
            {
                if ( !_deferredRebuilds.TryGetValue( table, out var count ) )
                {
                    continue;
                }

                if ( count > 1 )
                {
                    _deferredRebuilds[table] = count - 1;
                    continue;
                }

                _deferredRebuilds.Remove( table );
                RebuildDisabledIndexes( table );
            }
        }

        /// <summary>
        /// Throws when any table still has a deferred rebuild or indexes this load turned off, so a load never
        /// commits a Rock database with disabled indexes.
        /// </summary>
        public void RequireIndexesRebuilt()
        {
            WaitForBackground();
            var tables = _deferredRebuilds.Keys.Concat( _disabledIndexes.Keys ).Distinct( StringComparer.OrdinalIgnoreCase ).ToList();
            if ( tables.Count > 0 )
            {
                throw new InvalidOperationException( $"The load ended with indexes still off on {string.Join( ", ", tables )}." );
            }
        }

        private readonly Dictionary<string, List<string>> _disabledIndexes = new Dictionary<string, List<string>>( StringComparer.OrdinalIgnoreCase );
        private readonly Dictionary<string, int> _deferredRebuilds = new Dictionary<string, int>( StringComparer.OrdinalIgnoreCase );

        /*
            10/15/26 - CLAUDE

            Large tables (FinancialTransaction has 21 nonclustered indexes) load several
            times faster when their nonclustered indexes are disabled during the copy and
            rebuilt once afterward. Unique indexes are still enforced when they rebuild,
            so a duplicate still fails the load.

            Reason: Index maintenance was most of the Full 7 load time.

            10/16/26 - CLAUDE

            Only the indexes that were disabled are rebuilt. ALTER INDEX ALL also rebuilt the
            clustered index, which rewrote the whole table after every large copy. The cutoff is
            10,000 rows (it was 50,000): Person, Group, and GroupMember have many indexes and load
            20,000 to 30,000 rows in Full 7, and copying them with the indexes off is faster too.

            Reason: The clustered rebuild was most of the cost of each large copy.
        */

        /// <summary>
        /// The row count at which a bulk copy disables and rebuilds the table's nonclustered indexes.
        /// </summary>
        private const int LargeLoadRows = 10000;

        /// <summary>
        /// Disables every enabled nonclustered index of a table and returns their names.
        /// </summary>
        private List<string> DisableNonclusteredIndexes( string table )
        {
            var names = Query( "SELECT [name] FROM sys.indexes WHERE [object_id] = OBJECT_ID( @Table ) AND [type_desc] = 'NONCLUSTERED' AND [is_disabled] = 0", P( "@Table", table ) ).Select( r => ( string ) r["name"] ).ToList();
            foreach ( var name in names )
            {
                Execute( $"ALTER INDEX [{name}] ON [{table}] DISABLE" );
            }

            return names;
        }

        /// <summary>
        /// Rebuilds the indexes this load disabled on a table, if any.
        /// </summary>
        private void RebuildDisabledIndexes( string table )
        {
            if ( !_disabledIndexes.TryGetValue( table, out var names ) )
            {
                return;
            }

            _disabledIndexes.Remove( table );

            var timer = System.Diagnostics.Stopwatch.StartNew();
            foreach ( var name in names )
            {
                Execute( $"ALTER INDEX [{name}] ON [{table}] REBUILD" );
            }

            Timings.Add( new LoadTiming( LoadTimingKind.IndexRebuild, table, TimingStep, timer.ElapsedMilliseconds ) );
        }

        /// <summary>
        /// When set, records every column written, Guid named, and procedure run (see <see cref="WriteRecorder"/>).
        /// </summary>
        public WriteRecorder Recorder { get; set; }

        /// <summary>
        /// Where the load reports its progress. Reports nothing until a load sets it.
        /// </summary>
        public LoadLog Log { get; set; } = new LoadLog( null );

        /// <summary>
        /// Each bulk copy and index rebuild, with the step it ran in, for the end-of-load timing report.
        /// </summary>
        public List<LoadTiming> Timings { get; } = new List<LoadTiming>();

        /// <summary>
        /// Creates a command bound to the open transaction. Use it directly for commands that need special
        /// parameters, such as a table-valued parameter for a stored procedure.
        /// </summary>
        public SqlCommand CreateCommand( string sql, params SqlParameter[] parameters )
        {
            WaitForBackground();
            var command = new SqlCommand( sql, _connection, _transaction )
            {
                CommandTimeout = CommandTimeoutSeconds
            };
            command.Parameters.AddRange( parameters );
            Recorder?.RecordCommand( command );
            return command;
        }

        /// <inheritdoc/>
        public void Dispose()
        {
            try
            {
                WaitForBackground();
            }
            catch
            {
            }

            _transaction?.Dispose();
            _connection.Dispose();
        }
    }
}
