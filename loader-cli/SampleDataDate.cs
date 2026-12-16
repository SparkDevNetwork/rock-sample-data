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

using RockSampleData.Loader.Database;

using static RockSampleData.Loader.Database.RockDatabase;

namespace RockSampleData.LoaderCli
{
    /// <summary>
    /// Rock's sample data date: the system setting that tells Rock this database holds sample data. Rock's
    /// impact statistics leave out a site that has it (decision D-clilatest-3).
    /// </summary>
    internal static class SampleDataDate
    {
        // Rock's SystemKey.SystemSetting.SAMPLEDATA_DATE.
        private const string SettingKey = "com.rockrms.sampledata.datetime";

        private static readonly Guid TextFieldTypeGuid = new Guid( "9C204CD0-1233-41C5-818A-C5DA439445AA" );

        /// <summary>
        /// Sets the date to now, as Rock's installer block does after a load with SystemSettings.SetValue: the value
        /// in the default value of a text attribute qualified as a system setting.
        /// </summary>
        public static void Save( string connectionString )
        {
            var now = DateTime.Now;
            using var db = new RockDatabase( connectionString );
            var updated = db.Execute( "UPDATE [Attribute] SET [DefaultValue] = @Value, [ModifiedDateTime] = @Now WHERE [EntityTypeId] IS NULL AND [EntityTypeQualifierColumn] = 'SystemSetting' AND [Key] = @Key",
                P( "@Value", now.ToString( "s" ) ), P( "@Now", now ), P( "@Key", SettingKey ) );
            if ( updated == 0 )
            {
                db.Execute( @"
INSERT INTO [Attribute] ( [IsSystem], [FieldTypeId], [EntityTypeQualifierColumn], [EntityTypeQualifierValue], [Key], [Name], [Order], [IsGridColumn], [DefaultValue], [IsMultiValue], [IsRequired], [Guid], [CreatedDateTime], [ModifiedDateTime] )
VALUES ( 0, @FieldType, 'SystemSetting', '', @Key, @Key, 0, 0, @Value, 0, 0, NEWID(), @Now, @Now )",
                    P( "@FieldType", db.RequireIdByGuid( "FieldType", TextFieldTypeGuid ) ), P( "@Key", SettingKey ), P( "@Value", now.ToString( "s" ) ), P( "@Now", now ) );
            }
        }
    }
}
