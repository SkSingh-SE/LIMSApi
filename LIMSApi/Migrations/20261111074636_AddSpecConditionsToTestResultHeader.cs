using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace LIMSApi.Migrations
{
    /// <inheritdoc />
    public partial class AddSpecConditionsToTestResultHeader : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "SpecDimLowerSymbol",
                table: "TestResultHeaders",
                type: "nvarchar(10)",
                maxLength: 10,
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "SpecDimLowerValue",
                table: "TestResultHeaders",
                type: "decimal(18,6)",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "SpecDimUpperSymbol",
                table: "TestResultHeaders",
                type: "nvarchar(10)",
                maxLength: 10,
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "SpecDimUpperValue",
                table: "TestResultHeaders",
                type: "decimal(18,6)",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "SpecDimensionalFactorID",
                table: "TestResultHeaders",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "SpecHeatTreatmentID",
                table: "TestResultHeaders",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "SpecProductConditionID1",
                table: "TestResultHeaders",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "SpecProductConditionID2",
                table: "TestResultHeaders",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "SpecProductSizeMasterID",
                table: "TestResultHeaders",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "SpecSpecimenOrientationID",
                table: "TestResultHeaders",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "SpecTestCondition",
                table: "TestResultHeaders",
                type: "nvarchar(200)",
                maxLength: 200,
                nullable: true);

            // These two columns may already exist (applied outside EF); add only if missing.
            migrationBuilder.Sql("IF COL_LENGTH('SpecimenOrientationMasters', 'TestMethodSpecificationID') IS NULL ALTER TABLE SpecimenOrientationMasters ADD TestMethodSpecificationID bigint NULL;");
            migrationBuilder.Sql("IF COL_LENGTH('SpecimenOrientationMasters', 'TestStandardName') IS NULL ALTER TABLE SpecimenOrientationMasters ADD TestStandardName nvarchar(100) NULL;");

            migrationBuilder.AlterColumn<string>(
                name: "FactorType",
                table: "DimensionalFactorMasters",
                type: "nvarchar(50)",
                maxLength: 50,
                nullable: true,
                oldClrType: typeof(string),
                oldType: "nvarchar(50)",
                oldMaxLength: 50);

            migrationBuilder.CreateIndex(
                name: "IX_TestResultHeaders_SpecDimensionalFactorID",
                table: "TestResultHeaders",
                column: "SpecDimensionalFactorID");

            migrationBuilder.CreateIndex(
                name: "IX_TestResultHeaders_SpecHeatTreatmentID",
                table: "TestResultHeaders",
                column: "SpecHeatTreatmentID");

            migrationBuilder.CreateIndex(
                name: "IX_TestResultHeaders_SpecProductConditionID1",
                table: "TestResultHeaders",
                column: "SpecProductConditionID1");

            migrationBuilder.CreateIndex(
                name: "IX_TestResultHeaders_SpecProductConditionID2",
                table: "TestResultHeaders",
                column: "SpecProductConditionID2");

            migrationBuilder.CreateIndex(
                name: "IX_TestResultHeaders_SpecProductSizeMasterID",
                table: "TestResultHeaders",
                column: "SpecProductSizeMasterID");

            migrationBuilder.CreateIndex(
                name: "IX_TestResultHeaders_SpecSpecimenOrientationID",
                table: "TestResultHeaders",
                column: "SpecSpecimenOrientationID");

            migrationBuilder.AddForeignKey(
                name: "FK_TestResultHeaders_DimensionalFactorMasters_SpecDimensionalFactorID",
                table: "TestResultHeaders",
                column: "SpecDimensionalFactorID",
                principalTable: "DimensionalFactorMasters",
                principalColumn: "ID");

            migrationBuilder.AddForeignKey(
                name: "FK_TestResultHeaders_HeatTreatmentMasters_SpecHeatTreatmentID",
                table: "TestResultHeaders",
                column: "SpecHeatTreatmentID",
                principalTable: "HeatTreatmentMasters",
                principalColumn: "ID");

            migrationBuilder.AddForeignKey(
                name: "FK_TestResultHeaders_ProductConditionMasters_SpecProductConditionID1",
                table: "TestResultHeaders",
                column: "SpecProductConditionID1",
                principalTable: "ProductConditionMasters",
                principalColumn: "ID");

            migrationBuilder.AddForeignKey(
                name: "FK_TestResultHeaders_ProductConditionMasters_SpecProductConditionID2",
                table: "TestResultHeaders",
                column: "SpecProductConditionID2",
                principalTable: "ProductConditionMasters",
                principalColumn: "ID");

            migrationBuilder.AddForeignKey(
                name: "FK_TestResultHeaders_ProductSizeMasters_SpecProductSizeMasterID",
                table: "TestResultHeaders",
                column: "SpecProductSizeMasterID",
                principalTable: "ProductSizeMasters",
                principalColumn: "ID");

            migrationBuilder.AddForeignKey(
                name: "FK_TestResultHeaders_SpecimenOrientationMasters_SpecSpecimenOrientationID",
                table: "TestResultHeaders",
                column: "SpecSpecimenOrientationID",
                principalTable: "SpecimenOrientationMasters",
                principalColumn: "ID");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_TestResultHeaders_DimensionalFactorMasters_SpecDimensionalFactorID",
                table: "TestResultHeaders");

            migrationBuilder.DropForeignKey(
                name: "FK_TestResultHeaders_HeatTreatmentMasters_SpecHeatTreatmentID",
                table: "TestResultHeaders");

            migrationBuilder.DropForeignKey(
                name: "FK_TestResultHeaders_ProductConditionMasters_SpecProductConditionID1",
                table: "TestResultHeaders");

            migrationBuilder.DropForeignKey(
                name: "FK_TestResultHeaders_ProductConditionMasters_SpecProductConditionID2",
                table: "TestResultHeaders");

            migrationBuilder.DropForeignKey(
                name: "FK_TestResultHeaders_ProductSizeMasters_SpecProductSizeMasterID",
                table: "TestResultHeaders");

            migrationBuilder.DropForeignKey(
                name: "FK_TestResultHeaders_SpecimenOrientationMasters_SpecSpecimenOrientationID",
                table: "TestResultHeaders");

            migrationBuilder.DropIndex(
                name: "IX_TestResultHeaders_SpecDimensionalFactorID",
                table: "TestResultHeaders");

            migrationBuilder.DropIndex(
                name: "IX_TestResultHeaders_SpecHeatTreatmentID",
                table: "TestResultHeaders");

            migrationBuilder.DropIndex(
                name: "IX_TestResultHeaders_SpecProductConditionID1",
                table: "TestResultHeaders");

            migrationBuilder.DropIndex(
                name: "IX_TestResultHeaders_SpecProductConditionID2",
                table: "TestResultHeaders");

            migrationBuilder.DropIndex(
                name: "IX_TestResultHeaders_SpecProductSizeMasterID",
                table: "TestResultHeaders");

            migrationBuilder.DropIndex(
                name: "IX_TestResultHeaders_SpecSpecimenOrientationID",
                table: "TestResultHeaders");

            migrationBuilder.DropColumn(
                name: "SpecDimLowerSymbol",
                table: "TestResultHeaders");

            migrationBuilder.DropColumn(
                name: "SpecDimLowerValue",
                table: "TestResultHeaders");

            migrationBuilder.DropColumn(
                name: "SpecDimUpperSymbol",
                table: "TestResultHeaders");

            migrationBuilder.DropColumn(
                name: "SpecDimUpperValue",
                table: "TestResultHeaders");

            migrationBuilder.DropColumn(
                name: "SpecDimensionalFactorID",
                table: "TestResultHeaders");

            migrationBuilder.DropColumn(
                name: "SpecHeatTreatmentID",
                table: "TestResultHeaders");

            migrationBuilder.DropColumn(
                name: "SpecProductConditionID1",
                table: "TestResultHeaders");

            migrationBuilder.DropColumn(
                name: "SpecProductConditionID2",
                table: "TestResultHeaders");

            migrationBuilder.DropColumn(
                name: "SpecProductSizeMasterID",
                table: "TestResultHeaders");

            migrationBuilder.DropColumn(
                name: "SpecSpecimenOrientationID",
                table: "TestResultHeaders");

            migrationBuilder.DropColumn(
                name: "SpecTestCondition",
                table: "TestResultHeaders");

            migrationBuilder.DropColumn(
                name: "TestMethodSpecificationID",
                table: "SpecimenOrientationMasters");

            migrationBuilder.DropColumn(
                name: "TestStandardName",
                table: "SpecimenOrientationMasters");

            migrationBuilder.AlterColumn<string>(
                name: "FactorType",
                table: "DimensionalFactorMasters",
                type: "nvarchar(50)",
                maxLength: 50,
                nullable: false,
                defaultValue: "",
                oldClrType: typeof(string),
                oldType: "nvarchar(50)",
                oldMaxLength: 50,
                oldNullable: true);
        }
    }
}
