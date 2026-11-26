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

using RockSampleData.Loader.Database;
using RockSampleData.Loader.Generation;
using RockSampleData.Loader.Loading;
using RockSampleData.Loader.Model;
using RockSampleData.Loader.Packages;
using RockSampleData.Loader.Validation;

namespace RockSampleData.Loader
{
    /// <summary>
    /// Installs a dataset package into a fresh Rock database: generates the timeline for the
    /// install day and bulk-loads it, all in one transaction.
    /// </summary>
    public static class DatasetLoader
    {
        /// <summary>
        /// The step that checks the Cast expectations. It runs only when <see cref="DatasetLoadOptions.IsCastExpectationsChecked"/> is true.
        /// </summary>
        private const string CastExpectationsStep = "Cast expectations";

        /// <summary>
        /// Every load step in order, with the part it belongs to. Null is a step that always runs, except the
        /// Cast expectations, which run only when asked.
        /// </summary>
        private static readonly (string Name, SampleDataPart? Part)[] Steps =
        {
            ("Configuration", null),
            ("People", null),
            ("Photos", SampleDataPart.Photos),
            ("Attendance", SampleDataPart.Attendance),
            ("Achievements", SampleDataPart.Attendance),
            ("Small groups", SampleDataPart.SmallGroups),
            ("Serving", SampleDataPart.Serving),
            ("Connection requests", SampleDataPart.Serving),
            ("Background checks", SampleDataPart.BackgroundChecks),
            ("Giving", SampleDataPart.Giving),
            ("Giving analytics", SampleDataPart.Giving),
            ("Giving alerts", SampleDataPart.Giving),
            ("Family analytics", null),
            ("Prayer", SampleDataPart.Prayer),
            ("Notes", SampleDataPart.Notes),
            ("Reminders", SampleDataPart.Reminders),
            ("Benevolence", SampleDataPart.Benevolence),
            ("Steps", SampleDataPart.Steps),
            ("Assessments", SampleDataPart.Assessments),
            ("Peer network", null),
            ("Data views", null),
            ("Calendar", SampleDataPart.Calendar),
            ("Registrations", SampleDataPart.Registrations),
            ("Person attributes", null),
            ("Communications", SampleDataPart.Communications),
            ("Reports", null),
            ("Adaptive messages", null),
            ("Content", SampleDataPart.Content),
            ("Staff homepage", null),
            ("Signals", null),
            ("Personal links", null),
            ("Tags", null),
            ("Logins", null),
            ("Data integrity", null),
            ("Duplicates", null),
            ("Rock metrics", null),
            (CastExpectationsStep, null),
            ("Check images", SampleDataPart.CheckImages)
        };

        /// <summary>
        /// Loads the package. Everything rolls back if any step fails, and the step's error is thrown. When the
        /// rollback fails too, the step's error is still the one thrown, with the rollback's in its
        /// <see cref="Exception.Data"/> under <see cref="RollbackErrorKey"/>.
        /// </summary>
        /// <exception cref="DatabaseNotReadyException">The database has people beyond a new Rock install, or another load is running. Nothing was loaded.</exception>
        /// <exception cref="RockVersionMismatchException">The database's Rock is not the package's major release, or is unknown. Nothing was loaded.</exception>
        /// <exception cref="ArgumentException">The PasswordKey option is not hex.</exception>
        public static void Load( string connectionString, SampleDataPackage package, DatasetLoadOptions options = null )
        {
            options ??= new DatasetLoadOptions();
            var dataset = package.Manifest.Dataset;
            var foreignKey = $"SampleData:{dataset}";
            var source = new SampleDataSource( package );
            var parts = SampleDataParts.WithDependencies( options.Parts ?? SampleDataParts.All.Select( p => p.Part ).ToList() );
            var keys = ReadKeys( options );
            if ( options.LoginPasswordHash != null && !LoginsLoader.IsBcryptHash( options.LoginPasswordHash ) )
            {
                throw new ArgumentException( "LoginPasswordHash must be a BCrypt hash, made the way Rock's Database login stores a password. Nothing was loaded." );
            }

            var log = new LoadLog( options.Progress ) { TotalSteps = Steps.Count( s => IsLoaded( s.Part, parts ) && ( s.Name != CastExpectationsStep || options.IsCastExpectationsChecked ) ) };

            using var db = new RockDatabase( connectionString ) { Recorder = options.Recorder, Log = log };

            // Every relative date counts back from the anchor. Tests pin it. Without one, it is the database
            // server's date, the clock Rock Cleanup uses for ages and daily counts (decision 152).
            var dates = new AnchorDates( options.Anchor ?? db.ServerToday() );

            db.BeginTransaction();
            try
            {
                // The lock and the guard run inside the load's transaction, so two loads can never both pass.
                if ( !db.TryLockLoad() )
                {
                    throw new DatabaseNotReadyException( new[] { "Another sample data load is running on this database. Try again when it finishes." } );
                }

                CheckReadiness( db, package.Manifest, options.RockVersion ?? RockVersionInfo.ReadRunning(), options.IsAnyRockVersionAllowed );

                var total = Stopwatch.StartNew();
                log.Write( $"Loading dataset {dataset} (built from {ShortCommit( package.Manifest )} for Rock {package.Manifest.Rock?.MajorRelease}, verified on {package.Manifest.Rock?.Version}, anchor {dates.Anchor:yyyy-MM-dd}){( options.IsDryRun ? " (dry run)" : string.Empty )}" );

                LoadSteps( db, source, dataset, foreignKey, dates, options, parts, keys );
                db.RequireIndexesRebuilt();
                foreach ( var timing in db.Timings )
                {
                    log.WriteTiming( timing.Kind == LoadTimingKind.BulkCopy
                        ? $"    bulk {timing.Name,-14} {timing.Rows,8:N0} rows {timing.Milliseconds,7:N0} ms"
                        : $"    index {timing.Name,-13} {string.Empty,13} {timing.Milliseconds,7:N0} ms", timing );
                }

                var finish = Stopwatch.StartNew();
                if ( options.IsDryRun )
                {
                    db.Rollback();
                    log.WriteTiming( $"  (Rollback: {finish.ElapsedMilliseconds:N0} ms)", new LoadTiming( LoadTimingKind.Load, "Rollback", null, finish.ElapsedMilliseconds ) );
                    log.WriteTiming( $"Dry run complete in {total.ElapsedMilliseconds:N0} ms. Everything was rolled back.", new LoadTiming( LoadTimingKind.Load, "Load", null, total.ElapsedMilliseconds ) );
                }
                else
                {
                    db.Commit();
                    log.WriteTiming( $"  (Commit: {finish.ElapsedMilliseconds:N0} ms)", new LoadTiming( LoadTimingKind.Load, "Commit", null, finish.ElapsedMilliseconds ) );
                    log.WriteTiming( $"Done in {total.ElapsedMilliseconds:N0} ms.", new LoadTiming( LoadTimingKind.Load, "Load", null, total.ElapsedMilliseconds ) );
                }
            }
            catch ( Exception error )
            {
                RollBackAfterFailure( error, db.Rollback );
                throw;
            }
        }

        /// <summary>
        /// The key in a failed load's <see cref="Exception.Data"/> that holds its rollback's error, when the
        /// rollback failed too. The load's own error keeps its type and message.
        /// </summary>
        public const string RollbackErrorKey = "RockSampleData.RollbackError";

        /*
            11/17/26 - CLAUDE

            A load that failed rolled back and rethrew. When that rollback failed too, its error replaced
            the load's, so a person saw "This SqlTransaction has completed" instead of what went wrong.
            A caller such as Rock's installer block may act on the error's type and message, so the load's
            own error is rethrown as it was, and the rollback's error rides along in its Data.

            Reason: A failed load must show what went wrong, not its rollback's error (decision 278).
        */

        /// <summary>
        /// Rolls back after a failed load. A rollback that fails too never replaces the load's error: its error
        /// is attached to the load's error under <see cref="RollbackErrorKey"/>.
        /// </summary>
        internal static void RollBackAfterFailure( Exception error, Action rollBack )
        {
            try
            {
                rollBack();
            }
            catch ( Exception rollbackError )
            {
#if NETFRAMEWORK
                // .NET Framework's Exception.Data takes only serializable values, so any other error is attached as text.
                error.Data[RollbackErrorKey] = rollbackError.GetType().IsSerializable ? rollbackError : ( object ) rollbackError.ToString();
#else
                error.Data[RollbackErrorKey] = rollbackError;
#endif
            }
        }

        /// <summary>
        /// Checks whether a database can take sample data: a Rock database with no people beyond a new
        /// install. With a package, also checks that the database's Rock is the package's major release,
        /// reading the Rock version from the Rock.Version assembly this process runs (inside Rock).
        /// It never honors <see cref="DatasetLoadOptions.IsAnyRockVersionAllowed"/>; only a load does.
        /// <see cref="Load"/> runs the same check inside its transaction.
        /// </summary>
        public static DatabaseReadiness CheckDatabase( string connectionString, SampleDataPackage package = null )
        {
            return CheckDatabase( connectionString, package, RockVersionInfo.ReadRunning() );
        }

        /// <summary>
        /// Checks whether a database can take sample data, as <see cref="CheckDatabase(string, SampleDataPackage)"/>
        /// does, for a database whose Rock version is given, for example "20.0.10".
        /// </summary>
        public static DatabaseReadiness CheckDatabase( string connectionString, SampleDataPackage package, string rockVersion )
        {
            using var db = new RockDatabase( connectionString );
            return DatabaseReadiness.Read( db, package?.Manifest, rockVersion );
        }

        /// <summary>
        /// Checks the Cast expectations in a package against an already loaded database. Returns the
        /// number that fail.
        /// </summary>
        /// <param name="connectionString">The loaded database.</param>
        /// <param name="package">The package that was loaded.</param>
        /// <param name="parts">The parts that were loaded. Null checks every part.</param>
        /// <param name="progress">Receives each result line. Null reports nothing.</param>
        public static int CheckCastExpectations( string connectionString, SampleDataPackage package, IEnumerable<SampleDataPart> parts = null, IProgress<LoadProgressReport> progress = null )
        {
            using var db = new RockDatabase( connectionString ) { Log = new LoadLog( progress ) };
            return CastExpectations.Check( db, new SampleDataSource( package ), SampleDataParts.WithDependencies( parts ?? SampleDataParts.All.Select( p => p.Part ) ) );
        }

        /// <summary>
        /// The release-time parity test: after Rock's own Giving Automation job has run on a loaded
        /// database, compares what Rock wrote with the loader's port. Returns the number of differences.
        /// </summary>
        /// <param name="connectionString">The loaded database.</param>
        /// <param name="dataset">The dataset that was loaded, for example "core-1".</param>
        /// <param name="progress">Receives each result line. Null reports nothing.</param>
        public static int CheckGivingParity( string connectionString, string dataset, IProgress<LoadProgressReport> progress = null )
        {
            using var db = new RockDatabase( connectionString ) { Log = new LoadLog( progress ) };
            return new GivingAnalyticsLoader( db, new AnchorDates( DateTime.Today ), $"SampleData:{dataset}" ).CheckParity();
        }

        /// <summary>
        /// Refuses a database that is not ready, before anything is written. A database on another Rock
        /// major release, or an unknown Rock, gets a warning instead when any Rock version is allowed.
        /// </summary>
        private static void CheckReadiness( RockDatabase db, PackageManifest manifest, string rockVersion, bool isAnyVersionAllowed )
        {
            var readiness = DatabaseReadiness.Read( db, manifest, rockVersion );
            var mismatch = readiness.IsRockMismatch ? DatabaseReadiness.MismatchMessage( manifest, rockVersion ) : null;
            var problems = readiness.Problems.Where( p => !( isAnyVersionAllowed && p == mismatch ) ).ToList();
            if ( problems.Count == 1 && problems[0] == mismatch )
            {
                throw new RockVersionMismatchException( $"{mismatch} Use a package built for this Rock." );
            }

            if ( problems.Count > 0 )
            {
                throw new DatabaseNotReadyException( problems );
            }

            if ( mismatch != null )
            {
                db.Log.Write( $"Warning: {mismatch} Loading anyway." );
            }
        }

        /// <summary>
        /// Rock's keys: each one from the options when set, otherwise from the web.config. Null when there is no PasswordKey.
        /// </summary>
        private static RockKeys ReadKeys( DatasetLoadOptions options )
        {
            var webConfig = options.RockWebConfigPath == null ? (null, null) : RockKeys.ReadWebConfig( options.RockWebConfigPath );
            return RockKeys.FromKeys( options.PasswordKey ?? webConfig.PasswordKey, options.DataEncryptionKey ?? webConfig.DataEncryptionKey );
        }

        /*
            10/21/26 - CLAUDE

            Every step plans in memory whether or not its part loads, and only the writes are skipped.
            Planning reads only what earlier always-on steps wrote, and each piece of data draws from
            its own seeded stream, so skipping a part never changes the rows another part writes.
            Attendance and giving are planned even when they do not load, because serving, giving,
            prayer, and steps read those plans. A part another part's rows need is added by SampleDataParts.
            Steps are the one exception to planning everything: they plan from rows that small groups,
            serving, and giving wrote, so they plan only when they load, and they need those parts.
            Their student check-ins come from the attendance plan, so they do not need attendance.
            Only assessments, which need steps, read what they plan, and nothing reads what assessments write.

            Reason: A person can choose parts, and each chosen part looks the same as in a full load.
        */

        /// <summary>
        /// Runs every load step in order inside the open transaction, skipping the writes of parts not chosen.
        /// </summary>
        private static void LoadSteps( RockDatabase db, SampleDataSource source, string dataset, string foreignKey, AnchorDates dates, DatasetLoadOptions options, IReadOnlyCollection<SampleDataPart> parts, RockKeys keys )
        {
            var log = db.Log;
            var steps = new StepRunner( log, parts );

            steps.Begin( "Configuration" );
            var configuration = new ConfigurationLoader( db, source, dataset, foreignKey ) { Today = dates.Anchor.Date };
            configuration.Load();

            // Check-in set up on purpose: settings, labels, room limits, second rooms, and test check-in at every campus.
            // Serving's positions read the second rooms, so it runs first.
            var checkInSetup = new CheckInSetupLoader( db, source, foreignKey, configuration );
            checkInSetup.Load();
            var smallGroupSetup = new SmallGroupConfigurationLoader( db, source, foreignKey, configuration.CampusIds ).Load();
            var servingSetup = new ServingConfigurationLoader( db, source, foreignKey, configuration.CampusPlans ).Load();
            checkInSetup.LoadVolunteerTest( servingSetup );
            var connectionSetup = new ConnectionConfigurationLoader( db, source, foreignKey, configuration.CampusIds, servingSetup ).Load();
            LeaderRequirementSetup.Load( db, source.BackgroundChecks, dates, foreignKey );
            new CampaignLoader( db, source, dates, foreignKey ).Load();
            // Rock's Peer Network, on for the group types in configuration/peer-network.json (decision 328).
            var peerNetwork = new PeerNetworkLoader( db, source, dates, foreignKey ) { IsChecked = options.IsCastExpectationsChecked };
            peerNetwork.LoadSetup();
            var categoryCount = new CategoriesLoader( db, source, foreignKey ).Load();
            if ( categoryCount > 0 )
            {
                log.Write( $"  Church categories: {categoryCount}" );
            }

            // The person signal types are church setup, so the Safety Team Review data view can name its type.
            var signals = new SignalsLoader( db, source, dates, foreignKey, options.Seed );
            if ( signals.HasConfiguration )
            {
                log.Write( $"  Signal types: {signals.LoadTypes()}" );
            }

            // The Staff person attributes, in their category, with the block that shows them (decision 201).
            var staffLoader = new StaffLoader( db, source, dates, foreignKey );
            if ( staffLoader.HasAttributes )
            {
                log.Write( $"  Staff attributes: {staffLoader.LoadSetup()}" );
            }

            // The org chart's units in Rock's Organization Unit groups (decision 202).
            if ( staffLoader.HasOrgChart )
            {
                log.Write( $"  Org chart: {staffLoader.LoadOrgChartSetup()}" );
            }

            // Rock's person attributes the sample data fills, the Date Engaged attribute, and the schools near each campus.
            var personAttributes = new PersonAttributesLoader( db, source, dates, foreignKey, options.Seed );
            if ( personAttributes.HasConfiguration )
            {
                log.Write( $"  Person attributes: {personAttributes.LoadSetup( configuration.CampusIds.Keys )}" );
            }

            var profile = source.ReadProfile();
            var years = options.HistoryYears;
            var calendar = new SundayCalendar( dates.Anchor, years, profile );
            var seed = options.Seed;

            // Most of the Cast lives on the main campus. A Cast household on another campus, such as its campus
            // pastor's, comes only in a package with that campus (decision 199). Generated households come
            // from the dataset manifest's count per campus, or from the spike crowd, which spreads across the
            // dataset's campuses.
            steps.Begin( "People" );
            var mainCampusKey = source.Campuses.Campuses.Single( c => c.RockDefault ).Key;
            var households = source.ReadHouseholds();
            var offCampus = households.Where( h => h.CampusSlot != "main" && !string.IsNullOrEmpty( h.CampusSlot ) && !configuration.CampusIds.ContainsKey( h.CampusSlot ) ).Select( h => h.Key ).ToList();
            if ( offCampus.Count > 0 )
            {
                throw new InvalidDataException( $"The package has Cast households on campuses not in {dataset}: {string.Join( ", ", offCampus )}. The builder leaves them out." );
            }

            var castHouseholdKeys = households.Select( h => h.Key ).ToHashSet();
            var manifest = source.ReadDataset( dataset );

            // The Cast's small groups come from cast/groups. Generated households get theirs here, before
            // people load, so their new leaders load with the leader status.
            var groupPlans = source.ReadCastSmallGroupPlans();
            var groupLaunches = new GroupLaunchCalendar( source.Communications?.Events );
            var generator = new CrowdGenerator( profile, source, seed, dates.Anchor );
            List<CastHousehold> generated = null;

            // The Cast's duplicates, and the Crowd's once they are generated: merges load with people, and pairs after
            // Rock's duplicate finder runs.
            var duplicates = source.ReadCastDuplicates();
            using ( log.TimePart( "Generate the Crowd" ) )
            {
                if ( options.CrowdHouseholds is { } crowd )
                {
                    generated = generator.Generate( crowd, configuration.CampusIds.Keys.ToList(), mainCampusKey, years );
                }
                else if ( manifest?.GeneratedHouseholds?.PerCampus is { } perCampus )
                {
                    var unknownCampuses = perCampus.Keys.Except( configuration.CampusIds.Keys ).ToList();
                    if ( unknownCampuses.Count > 0 )
                    {
                        throw new InvalidOperationException( $"datasets/{dataset}.json lists generated households for campuses not in the dataset: {string.Join( ", ", unknownCampuses )}" );
                    }

                    var countsByCampus = configuration.CampusIds.Keys.Where( perCampus.ContainsKey ).Select( k => (k, perCampus[k]) ).ToList();
                    if ( manifest.GeneratedHouseholds.StatusWeights is { } statusWeights )
                    {
                        generator.UseStatusWeights( statusWeights );
                    }

                    generated = generator.Generate( countsByCampus, years );
                }

                if ( generated != null )
                {
                    var generatedPlans = GeneratedSmallGroups.Plan( source.SmallGroups, groupLaunches, profile, dates.Anchor, seed, generated, configuration.CampusIds.Keys, mainCampusKey, groupPlans, households );
                    households.AddRange( generated );
                    groupPlans.AddRange( generatedPlans );
                    var perCampusText = string.Join( ", ", generated.GroupBy( h => h.CampusSlot ).Select( g => $"{g.Key} {g.Count():N0}" ) );
                    log.Write( $"  Generated: {generated.Count:N0} households ({perCampusText}) and {generatedPlans.Count:N0} small groups ({steps.Elapsed:N0} ms)" );

                    // Businesses come after small groups are planned, so they never change a planned group.
                    var castMainCampusBusinesses = households.Count( h => h.Kind == "business" && castHouseholdKeys.Contains( h.Key ) );
                    var businesses = generator.GenerateBusinesses( generated, configuration.CampusIds.Keys.ToList(), mainCampusKey, castMainCampusBusinesses );
                    households.AddRange( businesses );
                    var businessText = string.Join( ", ", businesses.GroupBy( h => h.CampusSlot ).Select( g => $"{g.Key} {g.Count():N0}" ) );
                    log.Write( $"  Generated: {businesses.Count:N0} businesses ({businessText})" );

                    // A share of generated people have a second record. They come after every plan above, so no group
                    // or business sees them, and later steps leave Pending records out (decision 397).
                    var crowdDuplicates = generator.GenerateDuplicates( generated, duplicates.Crowd );
                    households.AddRange( crowdDuplicates.Records );
                    duplicates.Pairs.AddRange( crowdDuplicates.Pairs );
                    duplicates.Merges.AddRange( crowdDuplicates.Merges );
                    log.Write( $"  Generated: {crowdDuplicates.Pairs.Count + crowdDuplicates.Merges.Count:N0} duplicate records ({crowdDuplicates.Pairs.Count( p => p.DecisionValue == DuplicateDecision.Open ):N0} open, {crowdDuplicates.Pairs.Count( p => p.DecisionValue == DuplicateDecision.Ignored ):N0} set aside, {crowdDuplicates.Merges.Count:N0} merged)" );
                }
            }

            // Serving is planned before people load too, so new team leaders load as Leading. A leader who launched a
            // group from Ready to Lead was serving before then (decision 322).
            var readyToLead = groupLaunches.ReadyToLeadLeaders( groupPlans, source.SmallGroups, dates );
            List<ServingTeamPlan> servingPlans;
            using ( log.TimePart( "Plan serving" ) )
            {
                servingPlans = ServingPlanner.Plan( source.Serving, profile, dates, seed, households, castHouseholdKeys, source.ReadCastServingTeams(), configuration.CampusPlans, mainCampusKey, readyToLead );
            }

            var people = new PeopleLoader( db, source, dates, foreignKey, configuration.CampusIds, mainCampusKey );
            SecurityRolesLoader securityRoles;
            CheckInRelatives relatives;
            using ( log.TimePart( "Write people" ) )
            {
                people.Load( households, duplicates.Merges );

                // Known relationships, both halves: the Cast's lines and the Crowd's check-in adults, who the attendance
                // plan follows (decisions 365, 366, and 372).
                relatives = CheckInRelatives.Plan( source.CheckIn.Relationships, people.Households, castHouseholdKeys, dates.Anchor, seed );
                var relationships = new RelationshipsLoader( db, foreignKey );
                var statedRelationships = RelationshipsLoader.Stated( people.People );
                var generatedRelationships = relationships.Load( relatives.GeneratedRelationships );
                log.Write( $"  Known relationships: {relationships.Load( statedRelationships ):N0} stated ({statedRelationships.Count( r => r.Type == "business" ):N0} business contacts), {generatedRelationships:N0} generated Can check in pairs" );

                // Cast staff join the security roles their stories give them, all roles Rock ships.
                securityRoles = new SecurityRolesLoader( db, foreignKey );
                log.Write( $"  Security role memberships: {securityRoles.LoadCast( source, people.People.Values ):N0}" );

                // Each loaded staff member's title, department, campus, bio, quote, supervisor, and start date.
                if ( staffLoader.HasAttributes )
                {
                    var campusGuids = source.Campuses.Campuses.ToDictionary( c => c.Key, c => c.Guid );
                    log.Write( $"  Staff attribute values: {staffLoader.LoadValues( people, campusGuids ):N0}" );
                }

                // Each org chart unit's leader and staff.
                if ( staffLoader.HasOrgChart )
                {
                    log.Write( $"  Org chart members: {staffLoader.LoadOrgChartMembers( people ):N0}" );
                }

                // Each campus pastor leads their campus in Rock, so a baptism's follow-up goes to its campus's leader (decision 291).
                if ( source.Staff != null )
                {
                    var leaders = CampusPastors.Pick( people, people.Households.Where( h => !castHouseholdKeys.Contains( h.Cast.Key ) && h.Cast.Kind != "business" ), mainCampusKey, source.Staff );
                    log.Write( $"  Campus leaders: {CampusPastors.WriteLeaders( db, leaders, configuration.CampusIds )}" );
                }
            }

            // Every Cast person's delivered photo, plus pool faces for generated households when the dataset asks.
            if ( steps.Begin( "Photos" ) )
            {
                var photoPercent = manifest?.Photos?.GeneratedHouseholdPercent ?? 0;
                var photoLoader = new PhotoLoader( db, source, foreignKey, seed );
                photoLoader.Load( people.Households, castHouseholdKeys, photoPercent );
                log.Write( $"  Opportunity photos: {photoLoader.LoadOpportunityPhotos( connectionSetup.OpportunityIds )}" );

                // Each campus's exterior photo, on its Location (decision 317).
                log.Write( $"  Campus photos: {photoLoader.LoadCampusPhotos( configuration.CampusPlans.ToDictionary( c => c.Key, c => c.Value.LocationId ) )}" );

                // Each staff member's staff photo, as their Staff Photo attribute (decision 201).
                var staffPhotoAttribute = source.Staff?.Attributes.FirstOrDefault( a => a.Key == "StaffPhoto" );
                if ( staffLoader.HasAttributes && staffPhotoAttribute != null )
                {
                    log.Write( $"  Staff photos: {photoLoader.LoadStaffPhotos( people.Households, staffPhotoAttribute.Guid )}" );
                }
            }

            // Sunday attendance, small group attendance, and serving requests all copy into Attendance. Its
            // indexes are rebuilt once, after every copy; nothing reads Attendance in between.
            db.DeferIndexRebuild( "Attendance" );

            var isAttendanceLoaded = steps.Begin( "Attendance" );

            // Each campus's kiosks and label printers, given every room check-in set up (decision 360).
            var devices = new CheckInDevicesLoader( db, source, configuration, foreignKey ).Load();
            var attendance = new AttendanceLoader( db, calendar, dates, configuration, devices, foreignKey, seed ) { Relatives = relatives };
            using ( log.TimePart( "Plan attendance" ) )
            {
                attendance.Plan( people.Households, castHouseholdKeys );
            }

            if ( isAttendanceLoaded )
            {
                using ( log.TimePart( "Write attendance" ) )
                {
                    attendance.Write();
                }
            }

            // The Student Path's camps, trips, decisions, and Student Leader steps come from the student check-ins just
            // planned. They are planned in every load, so the steps part copies them and the registrations part reads
            // them, and last summer's campers are the people with its camp step whichever parts load (decision 206).
            StudentPath studentPath = null;
            if ( source.Steps != null )
            {
                using ( log.TimePart( "Plan the Student Path" ) )
                {
                    var stepPeople = StepPerson.Of( people.Households ).Select( p => StepPerson.From( p.Household, p.Person, castHouseholdKeys.Contains( p.Household.Cast.Key ) ) ).ToList();
                    var studentCheckIns = attendance.CheckInDays( source.Steps.Programs.Where( p => p.Students != null ).SelectMany( p => p.Students.CheckInGroups ) );
                    studentPath = StudentPathPlanner.Plan( source.Steps, stepPeople, studentCheckIns, calendar.HistoryStart, dates.Anchor, seed );
                }
            }

            // Kids check-in streaks and achievements come straight from the check-ins just planned. They read the plan
            // in memory, not Attendance, and no later step reads what they write.
            if ( steps.Begin( "Achievements" ) )
            {
                new AchievementsLoader( db, source.Achievements, calendar, dates, foreignKey ).Load( attendance.CheckInSundaysByAlias, attendance.CheckInSundays );
            }

            if ( steps.Begin( "Small groups" ) )
            {
                new SmallGroupLoader( db, source.SmallGroups, smallGroupSetup, calendar, dates, foreignKey, seed, mainCampusKey, configuration.CampusIds ).Load( groupPlans, people );
                var groupPhotoCount = new PhotoLoader( db, source, foreignKey, seed ).LoadGroupPhotos( groupPlans );
                log.Write( $"  Group photos: {groupPhotoCount}" );
            }

            // Volunteers serve on the Sundays their family came, so serving follows Sunday attendance.
            if ( steps.Begin( "Serving" ) )
            {
                new ServingLoader( db, source.Serving, servingSetup, configuration.CampusPlans, dates, foreignKey, seed, devices, calendar.HistoryStart ) { StudentServiceRuns = attendance.StudentServiceRuns }
                    .Load( servingPlans, people, attendance.FamilySundays );
            }

            db.RebuildDeferredIndexes( "Attendance" );

            // Requests to serve end in the team memberships serving just loaded, so they follow it.
            if ( steps.Begin( "Connection requests" ) )
            {
                new ConnectionRequestLoader( db, source, connectionSetup, servingSetup, profile, dates, foreignKey, seed ).Load( servingPlans, people );
            }

            // A check's requirement results point at the team and leader memberships and the requests to serve just
            // written, so background checks follow them and read them back, like steps (SampleDataParts.All).
            if ( steps.Begin( "Background checks" ) )
            {
                if ( source.BackgroundChecks == null )
                {
                    log.Write( "  Skipped (this package has no configuration/background-checks.json)" );
                }
                else
                {
                    var castPersonGuids = people.Households.Where( h => castHouseholdKeys.Contains( h.Cast.Key ) ).SelectMany( h => h.Cast.Members ).Select( m => m.Guid ).ToHashSet();
                    log.Write( new BackgroundChecksLoader( db, source, dates, foreignKey, seed ).Load( people, castPersonGuids ) );
                }
            }

            // Rock's PasswordKey fills the check scanner's matching fields. Without it, the fields stay
            // empty and everything else still loads.
            var isGivingLoaded = steps.Begin( "Giving" );
            if ( isGivingLoaded )
            {
                log.Write( keys == null
                    ? "  No Rock PasswordKey (give a Rock web.config); check scanner fields stay empty"
                    : options.PasswordKey == null ? $"  Check scanner fields keyed from {options.RockWebConfigPath}" : "  Check scanner fields keyed from the given PasswordKey" );
            }

            // The building campaign's pledges are planned first, so the gifts that follow them are part of giving.
            // The pledges and campaign gifts are the giving part's rows, but the fund is church setup, so its goal
            // is written in every load (decision 126).
            var pledges = source.Campaign == null ? null : new PledgeLoader( db, source.Campaign, source.Accounts.Accounts.First( a => a.Name == source.Campaign.Fund ).Guid, dates, foreignKey, seed );
            GivingLoader giving;
            using ( log.TimePart( "Plan gifts" ) )
            {
                pledges?.Plan( people.Households, castHouseholdKeys, profile.Number( "giving.pctUnitsWithPledge", 12 ) / 100 );
                pledges?.WriteGoal();
                giving = new GivingLoader( db, source, profile, calendar, dates, configuration, attendance.FamilySundays, foreignKey, seed ) { Keys = keys, Campaign = pledges?.Giving, CheckWeightScale = manifest?.Giving?.CheckWeightScale ?? 1 };
                giving.Plan( people.Households, castHouseholdKeys );
            }

            if ( isGivingLoaded )
            {
                using ( log.TimePart( "Write gifts" ) )
                {
                    giving.Write();
                    pledges?.Write();

                    // Rock Cleanup's nightly campus tithe metric, from the postal codes of the families that gave.
                    log.Write( $"  Campus tithe metrics: {giving.UpdateCampusTitheMetric()}" );
                }
            }

            // Giving attributes, bins, and journey stages, as if Rock's Giving Automation job had run every night.
            GivingAnalyticsLoader analytics = null;
            if ( steps.Begin( "Giving analytics" ) )
            {
                analytics = new GivingAnalyticsLoader( db, dates, foreignKey ) { IsRefundChecked = options.IsCastExpectationsChecked };
                analytics.Load( giving.Gifts );
            }

            // The sample church's giving alert types, with the alerts Rock would have raised over the last year.
            if ( steps.Begin( "Giving alerts" ) )
            {
                new GivingAlertsLoader( db, source, foreignKey, analytics.RunAt, analytics.Gifts ).Load();
            }

            // eRA, as if Rock's Family Analytics job had run every Tuesday, then Rock's own giving and attendance counts. It
            // reads the families, gifts, and weekend attendance from the rows, so it always runs, and it comes before the
            // data views, which read Last Gave (decisions 323 to 326).
            steps.Begin( "Family analytics" );
            var familyAnalytics = new FamilyAnalyticsLoader( db, dates, calendar.HistoryStart, foreignKey ) { IsChecked = options.IsCastExpectationsChecked };
            familyAnalytics.Load();

            // Prayer requests and the prayer team's activity. Who asks depends on who attended, gave, or is in a group.
            var prayer = new PrayerLoader( db, source, dates, foreignKey, seed );
            if ( steps.Begin( "Prayer" ) )
            {
                prayer.Load( people.Households, attendance.FamilySundays, giving.QualifyingGifts, smallGroupSetup.GroupTypeId, calendar.HistoryStart, profile );

                // Rock Cleanup's daily interaction counts, for every channel that keeps them. Run after the last step that writes interactions.
                prayer.UpdateDailyCounts();
            }

            // Note types with their security, the Cast's hand-written notes, and generated notes for generated households.
            // Rock's DataEncryptionKey, read with the PasswordKey, turns staff mentions into real mentions.
            if ( steps.Begin( "Notes" ) )
            {
                new NotesLoader( db, source, profile, dates, foreignKey, seed, years, keys ).Load( people, castHouseholdKeys, mainCampusKey, securityRoles );
            }

            // Reminders staff set about the people they wrote notes on, and leaders' reminders about their groups. Both read
            // back what the notes and small groups steps wrote, so reminders need those parts (SampleDataParts.All).
            if ( steps.Begin( "Reminders" ) )
            {
                new RemindersLoader( db, source, dates, foreignKey, seed ).Load( people, castHouseholdKeys, smallGroupSetup.GroupTypeId );
            }

            // Requests for help come from people already in the data, and the case worker is Cast staff, so benevolence reads
            // only people.
            if ( steps.Begin( "Benevolence" ) )
            {
                log.Write( source.Benevolence == null
                    ? "  Skipped (this package has no configuration/benevolence.json)"
                    : new BenevolenceLoader( db, source, dates, foreignKey, seed ).Load( people, castHouseholdKeys, calendar.HistoryStart ) );
            }

            // The adult and student step programs. Every step comes from a record the earlier steps wrote: group and
            // team memberships, the giving journey, the Baptism Date (decision 86), and the student check-ins in the
            // attendance plan. Steps need giving (SampleDataParts.All), so the giving analytics have run whenever
            // steps load. The check-ins come from the plan, so steps do not need the Attendance part.
            (StepFacts Facts, StepPlan Plan) stepsLoaded = (null, null);
            if ( steps.Begin( "Steps" ) )
            {
                stepsLoaded = new StepsLoader( db, source, dates, foreignKey, seed, calendar.HistoryStart, smallGroupSetup.GroupTypeId, servingSetup.GroupTypeId )
                    .Load( people, castHouseholdKeys, attendance, studentPath, analytics.Gifts, analytics.FinalJourneyRun, readyToLead );

                // The follow-up workflows completed steps started, read back from the steps just written (issue 18).
                if ( stepsLoaded.Facts != null )
                {
                    var campusPastors = CampusPastors.Pick( people, people.Households.Where( h => !castHouseholdKeys.Contains( h.Cast.Key ) && h.Cast.Kind != "business" ), mainCampusKey, source.Staff );
                    new StepWorkflowsLoader( db, source, dates, foreignKey, seed ).Load( people, campusPastors, configuration.CampusIds );
                }
            }

            // Rock's five assessments. Classes ask on their own nights and leaders take theirs before leading, both read
            // from what the steps step wrote, so assessments need steps (SampleDataParts.All).
            if ( steps.Begin( "Assessments" ) )
            {
                if ( stepsLoaded.Facts == null )
                {
                    log.Write( "  Skipped (this package has no steps to follow)" );
                }
                else
                {
                    var campusPastors = CampusPastors.Pick( people, people.Households.Where( h => !castHouseholdKeys.Contains( h.Cast.Key ) && h.Cast.Kind != "business" ), mainCampusKey, source.Staff );
                    new AssessmentsLoader( db, source, dates, foreignKey, seed, calendar.HistoryStart ).Load( people, castHouseholdKeys, stepsLoaded.Facts, stepsLoaded.Plan, campusPastors );
                }
            }

            // The follows and the peer network, as Rock's Calculate Peer Network job's last two monthly runs left them. They
            // read the small groups, serving teams, and care notes from the rows, so they always run, after every step that
            // writes those (decisions 328 to 331).
            steps.Begin( "Peer network" );
            if ( peerNetwork.HasConfiguration )
            {
                var peerCampusPastors = CampusPastors.Pick( people, people.Households.Where( h => !castHouseholdKeys.Contains( h.Cast.Key ) && h.Cast.Kind != "business" ), mainCampusKey, source.Staff );
                peerNetwork.Load( peerCampusPastors, configuration.CampusIds, smallGroupSetup.GroupTypeId );
            }
            else
            {
                log.Write( "  Skipped (this package has no configuration/peer-network.json)" );
            }

            // The church's layered data views (docs/reporting.md). The group sync views are built on their foundations, so
            // they come before communications, and after steps, because the stage views match step types. A view that
            // needs a part this load left out is skipped.
            steps.Begin( "Data views" );
            var reporting = new ReportingLoader( db, source, dates, foreignKey, seed );
            reporting.WriteViews();

            // History takes thousands of rows from registrations, over a million from communications, then thousands more
            // from logins. Its indexes stay off until logins are written, and nothing in between reads it.
            db.DeferIndexRebuild( "History" );

            // The church's calendar. Its contacts are Cast staff and campus pastors, and its dates come from the same rules
            // steps and messages use, so it reads only configuration and people.
            List<PlannedEvent> calendarPlan = null;
            if ( steps.Begin( "Calendar" ) )
            {
                calendarPlan = new CalendarLoader( db, source, dates, foreignKey, seed, calendar.HistoryStart ).Load( people, castHouseholdKeys, mainCampusKey, configuration.CampusPlans );
            }

            // Registrations link to the occurrences the calendar just wrote, so they take its plan instead of planning the
            // calendar again. Registrations need the calendar (SampleDataParts.All), so it has run whenever they load. Students
            // register from the Student Path plan, and adults and volunteers from the small group and serving plans, which
            // every load makes, so they need neither the steps, small groups, nor serving part.
            if ( steps.Begin( "Registrations" ) )
            {
                new RegistrationsLoader( db, source, dates, dataset, foreignKey, seed ).Load( calendarPlan, people, configuration.CampusPlans, studentPath, groupPlans, servingPlans, mainCampusKey, castHouseholdKeys );
            }

            // Rock's person attributes: the Cast's own values, drawn values for generated people, and Date Engaged and
            // envelopes from the rows. A kid's allergy from a registration form comes first, so this follows registrations,
            // and nothing after it reads these values.
            steps.Begin( "Person attributes" );
            if ( personAttributes.HasConfiguration )
            {
                log.Write( "  " + personAttributes.LoadValues( new PersonAttributesLoader.Inputs
                {
                    People = people,
                    CastHouseholdKeys = castHouseholdKeys,
                    Attendance = attendance,
                    CheckInGroupIds = configuration.CheckInGroupIdsByKey,
                    LastSunday = calendar.Sundays.Last(),
                    HistoryStart = calendar.HistoryStart,
                    CheckGifts = isGivingLoaded ? giving.CheckGifts : null,
                    SmallGroupTypeId = smallGroupSetup.GroupTypeId,
                    ServingTypeId = servingSetup.GroupTypeId
                } ) );
            }
            else
            {
                log.Write( "  Skipped (this package has no configuration/person-attributes.json)" );
            }

            // The church's texting numbers, its branded template, and its communication lists. The lists copy the
            // serving teams, the small group leaders, and the prayer team, so communications need those parts, and
            // who is involved enough for a newsletter comes from the attendance and giving plans. Registrations come
            // first, because the Women's Retreat flow's goal names the retreat's registration instance (decision
            // 242).
            // Check images are drawn in code from the giving plan, so they draw in the background from here, while
            // Communications plans on one core and copies, and the Check images step writes them.
            var checkImages = new CheckImageLoader( db, dates, foreignKey, seed, source.Files );
            if ( parts.Contains( SampleDataPart.CheckImages ) )
            {
                checkImages.StartDrawing( giving.CheckGifts, options.CheckImageMonths ?? manifest?.CheckImages?.Months ?? 12 );
            }

            if ( steps.Begin( "Communications" ) )
            {
                new CommunicationsLoader( db, source, profile, dates, dataset, foreignKey, seed )
                    .Load( people, castHouseholdKeys, mainCampusKey, configuration.CampusIds, attendance.FamilySundays, giving.QualifyingGifts, prayer.TeamPersonIds, smallGroupSetup.GroupTypeId, servingSetup.GroupTypeId );
            }

            // The reports, and the data views that point at a registration view, so they come after registrations.
            steps.Begin( "Reports" );
            reporting.Finish();

            // A recurring flow fills each run after install from its guarded audience view, which exists only now.
            FlowLoader.LinkAudiences( db, source, seed );

            // Personalization segments and adaptive messages. Each segment is a data view, so they follow every step that
            // writes views. A segment whose view this load left out is skipped, with every adaptation that names it.
            steps.Begin( "Adaptive messages" );
            new AdaptiveMessagesLoader( db, source, dates, foreignKey, seed ).Load();

            // Rock's staff homepage. The weekly updates are the Content part. The metric history, the path metrics on
            // the block, and the Quick Links read whatever rows the load wrote, so they come after every data step and
            // always run (decisions 345 to 348).
            var staffHomepage = source.ReadStaffHomepage();
            var homepage = staffHomepage == null ? null : new StaffHomepageLoader( db, source, staffHomepage, dates, dates.Anchor.Date.Add( DateTime.Now.TimeOfDay ), foreignKey, seed );
            if ( steps.Begin( "Content" ) )
            {
                if ( homepage == null )
                {
                    log.Write( "  Skipped (this package has no configuration/staff-homepage.json)" );
                }
                else
                {
                    homepage.LoadUpdates( people.People, configuration.CampusPlans, calendar.HistoryStart );
                }
            }

            steps.Begin( "Staff homepage" );
            if ( homepage != null )
            {
                var (metricCount, valueCount) = homepage.LoadMetrics();
                log.Write( $"  Homepage metrics: {metricCount} with {valueCount:N0} values" );
                if ( staffHomepage.QuickLinks != null )
                {
                    log.Write( $"  Quick Links added: {homepage.AddQuickLinks()}" );
                }
            }

            // The Cast's signals and each campus pastor's Care Team Follow-ups. They read only people and staff.
            steps.Begin( "Signals" );
            var pastors = CampusPastors.Pick( people, people.Households.Where( h => !castHouseholdKeys.Contains( h.Cast.Key ) && h.Cast.Kind != "business" ), mainCampusKey, source.Staff );
            if ( signals.HasConfiguration )
            {
                log.Write( "  " + signals.Load( people, castHouseholdKeys, pastors ) );
            }
            else
            {
                log.Write( "  Skipped (this package has no configuration/signals.json)" );
            }

            // Shared and personal bookmarks. Each points at a page whose rows earlier steps wrote, so they come after every
            // step that writes a part, and a link to a part this load left out is skipped.
            steps.Begin( "Personal links" );
            var personalLinks = new PersonalLinksLoader( db, source, dates, foreignKey, seed );
            if ( personalLinks.HasConfiguration )
            {
                log.Write( "  " + personalLinks.Load( people, parts, pastors, configuration.CampusIds ) );
            }
            else
            {
                log.Write( "  Skipped (this package has no configuration/personal-links.json)" );
            }

            // The church's tags on people (decision 302). Jamal Pierce's tag holds people from Ready to Lead, a data
            // view, so tags follow every step that writes views. No step after this reads a tag.
            steps.Begin( "Tags" );
            log.Write( "  " + new TagsLoader( db, source, dates, foreignKey, seed ).Load( people, castHouseholdKeys, mainCampusKey ) );

            // Logins come last, because who has one reads the group, serving, and giving plans, and the prayer team and
            // app devices when those parts load. They load only with a password hash. Account protection follows
            // logins, security roles, and scheduled gifts, so every load sets it here.
            steps.Begin( "Logins" );
            var logins = new LoginsLoader( db, foreignKey );
            if ( options.LoginPasswordHash == null || source.Logins == null )
            {
                log.Write( options.LoginPasswordHash == null ? "  No password was given, so no logins were made." : "  Skipped (this package has no configuration/logins.json)" );
            }
            else
            {
                var plannedLogins = new LoginPlanner( source.Logins, dates, calendar.HistoryStart, seed ).Plan( new LoginInputs
                {
                    Households = people.Households,
                    CastHouseholdKeys = castHouseholdKeys,
                    CampusPastors = CampusPastors.Pick( people, people.Households.Where( h => !castHouseholdKeys.Contains( h.Cast.Key ) && h.Cast.Kind != "business" ), mainCampusKey, source.Staff ),
                    GroupPlans = groupPlans,
                    ServingPlans = servingPlans,
                    Gifts = giving.QualifyingGifts,
                    WebsiteSourceId = giving.WebsiteSourceId,
                    PrayerTeam = prayer.TeamPersonIds,
                    AppFirstSeen = logins.AppFirstSeen(),
                    TakenUserNames = logins.TakenUserNames(),
                    PeopleWithLogins = logins.PeopleWithLogins(),
                    RockRoleNames = source.SecurityRoles?.Roles.Select( r => r.Name ).ToHashSet() ?? new HashSet<string>()
                } );
                logins.Write( plannedLogins, options.LoginPasswordHash );
                var castPeople = people.Households.Where( h => castHouseholdKeys.Contains( h.Cast.Key ) ).SelectMany( h => h.Members ).Select( m => m.PersonId ).ToHashSet();
                var castLogins = plannedLogins.Count( l => castPeople.Contains( l.Person.PersonId ) );
                log.Write( $"  Logins: {plannedLogins.Count:N0} ({castLogins:N0} Cast, {plannedLogins.Count( l => !l.IsConfirmed ):N0} unconfirmed)" );

                // Each campus's kids check-in supervisor PIN, a PIN Authentication login (decision 367).
                var pins = checkInSetup.PlanSupervisors( people, servingPlans, dates.Anchor );
                logins.WritePins( pins );
                log.Write( $"  Check-in supervisor PINs: {pins.Count:N0}" );
            }

            log.Write( $"  Account protection profiles set: {logins.UpdateAccountProtection():N0}" );
            db.RebuildDeferredIndexes( "History" );

            // The Data Integrity pages' designed problems come after every part that writes people, gifts, groups, and notes,
            // since a Cast record's date must come before them, and before the attribute value save hook, which fills the
            // workflow values' person columns.
            steps.Begin( "Data integrity" );
            List<string> integrityLines;
            using ( log.TimePart( "Designed problems and record dates" ) )
            {
                integrityLines = new DataIntegrityLoader( db, source, dates, foreignKey, profile, calendar.HistoryStart ).Load( people, castHouseholdKeys, parts.Contains( SampleDataPart.Photos ) );
            }

            foreach ( var line in integrityLines )
            {
                log.Write( line );
            }

            // Rock's visit dates procedure reads each record's date, so it runs once every record has one (decision 393).
            using ( log.TimePart( "Rock's visit dates procedure" ) )
            {
                log.Write( familyAnalytics.WriteVisitDates() );
            }

            // Every part has written its attribute values, so Rock's save hook runs over them once (decision 249).
            using ( log.TimePart( "Rock's attribute value save hook" ) )
            {
                log.Write( $"  Attribute value columns Rock's save hook fills: {AttributeValueHook.Apply( db, foreignKey, dates.Anchor, familyAnalytics.ProcedureAttributeIds ):N0} values set" );
            }

            // Rock's duplicate finder runs last, after every person, phone, and address, so the Calculate Person Duplicates
            // job finds nothing new on its first night. The Cast's merges, decisions, and merge requests come with it.
            steps.Begin( "Duplicates" );
            new DuplicatesLoader( db, dates, foreignKey ).Load( people, duplicates );

            // The history of the church's metrics and of Rock's own. Each value reads the rows the load wrote, the duplicate
            // records, Rock's visit dates, and the attribute values Rock's save hook filled among them, so it comes after
            // every data step and always runs. The path metrics join the staff homepage block once they exist.
            steps.Begin( "Rock metrics" );
            using ( log.TimePart( "Church metrics" ) )
            {
                reporting.WriteMetrics();
            }

            if ( homepage != null && staffHomepage.PathMetrics && source.Reporting != null )
            {
                log.Write( $"  Path metrics on the homepage: {homepage.AddPathMetrics( source.Reporting.PathMetrics )}" );
            }

            var rockMetrics = source.ReadRockMetrics();
            if ( rockMetrics == null )
            {
                log.Write( "  Skipped (this package has no configuration/rock-metrics.json)" );
            }
            else
            {
                var rockMetricsLoader = new RockMetricsLoader( db, source, rockMetrics, dates.Anchor.Date.Add( DateTime.Now.TimeOfDay ), foreignKey, seed );
                var (rockMetricCount, rockValueCount) = rockMetricsLoader.Load();
                log.Write( $"  Rock metrics: {rockMetricCount} with {rockValueCount:N0} values" );

                // Rock Cleanup's nightly campus average weekend attendance, from the Total Weekend Attendance values.
                log.Write( $"  Campus average weekend attendance: {rockMetricsLoader.UpdateCampusAverageWeekendAttendance()}" );
            }

            /*
                10/30/26 - CLAUDE

                The Cast expectations check that the people documentation and tests lean on still show what their
                stories say. They are a check for those who build the sample data, and the verify tool holds every
                release to them. A person installing through Rock's block saw "WARNING: 1 of 437 Cast expectations do
                not hold" on a complete install, which read as a failure. So only a caller that asks runs them.

                Reason: People installing see only what matters to them (decision 217).
            */
            if ( options.IsCastExpectationsChecked )
            {
                steps.Begin( CastExpectationsStep );
                CastExpectations.Check( db, source, parts, dates.Anchor );
            }
            else
            {
                steps.Skip( CastExpectationsStep );
            }

            // Scanned check images are the slowest step, so the CLI leaves them out unless asked.
            if ( steps.Begin( "Check images", $"  Skipped ({giving.CheckGifts.Count:N0} check gifts have no images). Turn on check images to draw them." ) )
            {
                checkImages.Load( options.CheckImageCopyFolder );
            }

            steps.Finish();
        }

        /// <summary>
        /// Whether a step of this part runs. A step with no part always runs.
        /// </summary>
        private static bool IsLoaded( SampleDataPart? part, IReadOnlyCollection<SampleDataPart> parts ) => part == null || parts.Contains( part.Value );

        private static string ShortCommit( PackageManifest manifest )
        {
            var commit = manifest.Source?.Commit ?? "unknown";
            return $"{( commit.Length > 7 ? commit.Substring( 0, 7 ) : commit )}{( manifest.Source?.IsModified == true ? " with changes" : string.Empty )}";
        }

        /// <summary>
        /// Walks <see cref="Steps"/> in order: reports each step, times it, and says whether its part loads.
        /// </summary>
        private sealed class StepRunner
        {
            private readonly LoadLog _log;
            private readonly IReadOnlyCollection<SampleDataPart> _parts;
            private readonly Stopwatch _timer = new Stopwatch();
            private int _next;
            private bool _isRunning;

            public StepRunner( LoadLog log, IReadOnlyCollection<SampleDataPart> parts )
            {
                _log = log;
                _parts = parts;
            }

            /// <summary>
            /// Milliseconds since the current step started.
            /// </summary>
            public long Elapsed => _timer.ElapsedMilliseconds;

            /// <summary>
            /// Finishes the step before and starts the next one, which must be <paramref name="name"/>.
            /// Returns false, after reporting it skipped, when the step's part does not load.
            /// </summary>
            public bool Begin( string name, string skippedLine = "  Skipped (not chosen)" )
            {
                FinishRunningStep();
                var step = _next < Steps.Length ? Steps[_next] : default;
                if ( step.Name != name )
                {
                    throw new InvalidOperationException( $"The load ran step \"{name}\" where DatasetLoader.Steps has \"{step.Name}\"." );
                }

                _next++;
                if ( !IsLoaded( step.Part, _parts ) )
                {
                    _log.Write( name );
                    _log.Write( skippedLine );
                    return false;
                }

                _log.StartStep( name );
                _isRunning = true;
                _timer.Restart();
                return true;
            }

            /// <summary>
            /// Finishes the step before and moves past the next one, which must be <paramref name="name"/>,
            /// without reporting it. For a step the caller did not ask for, such as the Cast expectations.
            /// </summary>
            public void Skip( string name )
            {
                FinishRunningStep();
                var step = _next < Steps.Length ? Steps[_next] : default;
                if ( step.Name != name )
                {
                    throw new InvalidOperationException( $"The load skipped step \"{name}\" where DatasetLoader.Steps has \"{step.Name}\"." );
                }

                _next++;
            }

            /// <summary>
            /// Finishes the last step. Every step in <see cref="Steps"/> must have been begun.
            /// </summary>
            public void Finish()
            {
                FinishRunningStep();
                if ( _next != Steps.Length )
                {
                    throw new InvalidOperationException( $"The load stopped before step \"{Steps[_next].Name}\"." );
                }
            }

            private void FinishRunningStep()
            {
                if ( !_isRunning )
                {
                    return;
                }

                var milliseconds = _timer.ElapsedMilliseconds;
                _log.WriteTiming( $"  ({milliseconds:N0} ms)", new LoadTiming( LoadTimingKind.Step, _log.CurrentStep, _log.CurrentStep, milliseconds ) );
                _log.FinishStep();
                _isRunning = false;
            }
        }
    }
}
