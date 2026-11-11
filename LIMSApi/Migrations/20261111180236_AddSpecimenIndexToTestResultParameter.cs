using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace LIMSApi.Migrations
{
    /// <inheritdoc />
    /// <remarks>
    /// Some databases already have TestResultParameters.SpecimenIndex as "int NOT NULL DEFAULT 0"
    /// (added outside EF by seed scripts). The model now uses a nullable int where NULL means
    /// "legacy row saved before specimen indexes existed". This migration therefore:
    ///  - adds the column as nullable when it is missing, or
    ///  - drops its default, makes it nullable and marks all existing rows as legacy (NULL).
    /// </remarks>
    public partial class AddSpecimenIndexToTestResultParameter : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(@"
IF COL_LENGTH('dbo.TestResultParameters', 'SpecimenIndex') IS NULL
BEGIN
    ALTER TABLE [dbo].[TestResultParameters] ADD [SpecimenIndex] int NULL;
END
ELSE
BEGIN
    DECLARE @df sysname;
    SELECT @df = dc.name
    FROM sys.default_constraints dc
    WHERE dc.parent_object_id = OBJECT_ID('dbo.TestResultParameters')
      AND COL_NAME(dc.parent_object_id, dc.parent_column_id) = 'SpecimenIndex';
    IF @df IS NOT NULL
        EXEC('ALTER TABLE [dbo].[TestResultParameters] DROP CONSTRAINT [' + @df + ']');

    ALTER TABLE [dbo].[TestResultParameters] ALTER COLUMN [SpecimenIndex] int NULL;
    EXEC('UPDATE [dbo].[TestResultParameters] SET [SpecimenIndex] = NULL');
END");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "SpecimenIndex",
                table: "TestResultParameters");
        }
    }
}
