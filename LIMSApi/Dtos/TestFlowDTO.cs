namespace LIMSApi.Dtos
{
    public class TestFlowDTO
    {
    }

    // ----- Orientation Mismatch Warning -----
    public class OrientationMismatchWarningDto
    {
        public long ParameterId { get; set; }
        public string ParameterName { get; set; } = string.Empty;
        public string RequiredOrientation { get; set; } = string.Empty;
        public string ActualOrientation { get; set; } = string.Empty;
        public long? SpecificationLineId { get; set; }
    }

    public class OrientationCheckResultDto
    {
        public bool HasMismatches { get; set; }
        public List<OrientationMismatchWarningDto> Warnings { get; set; } = new();
    }
    public class TestResultSaveDto
    {
        public long InwardId { get; set; }
        public long SampleId { get; set; }
        public long PlanId { get; set; }

        public List<TestResultGroupDto> GeneralTests { get; set; } = new();
        public List<TestResultGroupDto> ChemicalTests { get; set; } = new();
    }
    public class TestResultGroupDto
    {
        public long HeaderId { get; set; }          // Existing TestResultHeader ID
        public long GeneralTestId { get; set; }     // GeneralTest ID
        public long TestMethodId { get; set; }      // General/Chemical Method ID
        public long LaboratoryTestId { get; set; }  // LaboratoryTests table ID

        // Environmental Conditions (ISO 17025)
        public decimal? RoomTemperature { get; set; }
        public decimal? RoomHumidity { get; set; }

        // Equipment tracking (ISO 17025)
        public string? EquipmentIdsJson { get; set; }

        // Additional Test Information
        public string? TestPurpose { get; set; }
        public string? Remarks { get; set; }

        // Layout Template & Snapshot
        public long? LayoutTemplateId { get; set; }
        public int? LayoutVersion { get; set; }
        public string? LayoutSnapshotJson { get; set; }

        // Retest Linkage
        public long? RetestOfHeaderId { get; set; }
        public string? RetestReasonCode { get; set; }

        // UI transient state & SVG curves
        public string? ExecutionExtraJson { get; set; }

        // Specification conditions chosen on the left rail
        public long? SpecDimensionalFactorID { get; set; }
        public string? SpecDimLowerSymbol { get; set; }
        public decimal? SpecDimLowerValue { get; set; }
        public string? SpecDimUpperSymbol { get; set; }
        public decimal? SpecDimUpperValue { get; set; }
        public long? SpecHeatTreatmentID { get; set; }
        public long? SpecProductConditionID1 { get; set; }
        public long? SpecProductConditionID2 { get; set; }
        public long? SpecProductSizeMasterID { get; set; }
        public string? SpecTestCondition { get; set; }
        public long? SpecSpecimenOrientationID { get; set; }

        // Concurrency token
        public byte[]? RowVersion { get; set; }

        public List<TestResultParameterDto> Parameters { get; set; } = new();

        // Saved rows the user removed on the screen (e.g. specimen count lowered). Only rows without a value are deleted.
        public List<long>? RemovedParameterIds { get; set; }

        // Subset of RemovedParameterIds the user confirmed to remove although the row holds a result (value / remarks).
        // The old value goes to the audit trail. Rows with readings are still refused.
        public List<long>? DiscardedParameterIds { get; set; }

        public List<TestResultReadingDto>? Readings { get; set; }
        public List<TestResultLocationDto>? Locations { get; set; }
        public List<TestResultTraversePointDto>? TraversePoints { get; set; }
        public List<TestResultChecklistItemDto>? Checklist { get; set; }
        public List<TestResultObservationDto>? Observations { get; set; }
    }
    /// <summary>Result of a save for one test: the header ID and the saved row IDs in the order they were sent.</summary>
    public class SavedTestResultGroupDto
    {
        public long HeaderId { get; set; }
        public List<long> ParameterIds { get; set; } = new();
    }

    public class TestResultParameterDto
    {
        public long Id { get; set; }                 // TestResultParameter.ID
        public long ParameterID { get; set; }        // Master Parameter ID

        public string ParameterName { get; set; } = string.Empty;
        public string Unit { get; set; } = string.Empty;

        // Value entered or calculated
        public decimal? Value { get; set; }

        public string? Remarks { get; set; }

        // Specification limits
        public decimal? MinValue { get; set; }
        public decimal? MaxValue { get; set; }

        // Limit source of the row: the spec line the screen applied and the limits it took from it.
        // Only written when SpecFieldsSent is true (a sender that does not know these fields leaves them untouched).
        public decimal? SpecMinValue { get; set; }
        public decimal? SpecMaxValue { get; set; }
        public string? AcceptanceCriteria { get; set; }
        public bool? SpecFieldsSent { get; set; }

        // Evaluation flags
        public bool? IsWithinLimit { get; set; } = false;     // true / false based on min-max
        public bool? Altered { get; set; } = false;   // edited after initial entry

        // Formula / calculation metadata
        public string? Formula { get; set; }
        public bool? IsCalculated { get; set; }
        public int? FormulaVersion { get; set; }

        // Extra / optional parameters
        public bool? IsAdditional { get; set; }
        public long? SpecificationLineID { get; set; }

        // Billable flag (observed parameters excluded from pricing)
        public bool? IsBillable { get; set; } = true;

        // Reportability flag (Reportable on customer certificate vs Internal audit only)
        public bool? IsReportable { get; set; } = true;
        public string? ReportableOverrideReason { get; set; }

        // Concurrency token
        public byte[]? RowVersion { get; set; }

        // Unit conversion & display (for Report)
        public int DecimalPrecision { get; set; } = 2;
        public decimal ConversionFactor { get; set; } = 1;
        public decimal? ConvertedValue { get; set; }
        public string? SelectedUnit { get; set; }
        public string? TestMethodUsed { get; set; }

        // Specimen this row belongs to (0 = S1). Null = not sent; the saved value is kept.
        public int? SpecimenIndex { get; set; }
    }

    public class TestResultReadingDto
    {
        public long Id { get; set; }
        public long? TestResultParameterId { get; set; }
        public string ParameterCode { get; set; } = string.Empty;
        public string SpecimenCode { get; set; } = "S1";
        public string? LocationCode { get; set; }
        public int SequenceNo { get; set; } = 1;
        public decimal? Value { get; set; }
        public string? Unit { get; set; }
        public bool? IsVoided { get; set; } = false;
        public string? VoidReason { get; set; }
        public byte[]? RowVersion { get; set; }
    }

    public class TestResultLocationDto
    {
        public long Id { get; set; }
        public string LocationCode { get; set; } = string.Empty;
        public string DisplayName { get; set; } = string.Empty;
        public int SequenceNo { get; set; } = 1;
        public bool? IsRuntimeAdded { get; set; } = false;
        public string? AddedReason { get; set; }
        public bool? IsReportable { get; set; } = true;
        public bool? IsVoided { get; set; } = false;
        public string? VoidReason { get; set; }
        public byte[]? RowVersion { get; set; }
    }

    public class TestResultTraversePointDto
    {
        public long Id { get; set; }
        public string SpecimenCode { get; set; } = "S1";
        public int SequenceNo { get; set; } = 1;
        public decimal Distance { get; set; }
        public decimal? HardnessValue { get; set; }
        public string HardnessUnit { get; set; } = "HV 0.5";
        public bool? IsBelowCutoff { get; set; } = false;
        public bool? IsVoided { get; set; } = false;
        public byte[]? RowVersion { get; set; }
    }

    public class TestResultChecklistItemDto
    {
        public long Id { get; set; }
        public string ItemCode { get; set; } = string.Empty;
        public string ItemDescription { get; set; } = string.Empty;
        public string Status { get; set; } = "NA";
        public string? Remarks { get; set; }
        public long? CheckedBy { get; set; }
        public DateTime? CheckedAt { get; set; }
        public bool? IsReportable { get; set; } = false;
        public bool? IsVoided { get; set; } = false;
        public byte[]? RowVersion { get; set; }
    }

    public class TestResultObservationDto
    {
        public long Id { get; set; }
        public string ObservationCode { get; set; } = string.Empty;
        public string Category { get; set; } = "Remarks";
        public string ObservationText { get; set; } = string.Empty;
        public bool? IsRuntimeAdded { get; set; } = false;
        public string? AddedReason { get; set; }
        public bool? IsReportable { get; set; } = true;
        public bool? IsVoided { get; set; } = false;
        public string? VoidReason { get; set; }
        public byte[]? RowVersion { get; set; }
    }

    public class RetestComparisonDto
    {
        public string SpecimenCode { get; set; } = string.Empty;
        public string? LocationCode { get; set; }
        public string ParameterCode { get; set; } = string.Empty;
        public int ReadingSequence { get; set; }
        public decimal? OriginalValue { get; set; }
        public decimal? RetestValue { get; set; }
        public decimal? Difference { get; set; }
        public decimal? PercentageDeviation { get; set; }
    }

    public class TestResultAuditLogDto
    {
        public long Id { get; set; }
        public long TestResultHeaderId { get; set; }
        public string EntityName { get; set; } = string.Empty;
        public long EntityId { get; set; }
        public string FieldName { get; set; } = string.Empty;
        public string? OldValue { get; set; }
        public string? NewValue { get; set; }
        public string? ChangeReason { get; set; }
        public long ChangedBy { get; set; }
        public string? ChangedByName { get; set; }
        public DateTime ChangedOn { get; set; }
    }

    public class PatchExecutionSectionDto
    {
        public string SectionType { get; set; } = string.Empty;
        public List<TestResultReadingDto>? Readings { get; set; }
        public List<TestResultLocationDto>? Locations { get; set; }
        public List<TestResultTraversePointDto>? TraversePoints { get; set; }
        public List<TestResultChecklistItemDto>? Checklist { get; set; }
        public List<TestResultObservationDto>? Observations { get; set; }
        public string? CustomSectionDataJson { get; set; }
        public string? ChangeReason { get; set; }
    }

    public class MoveToLongTermDto
    {
        public long HeaderId { get; set; }
        public int DurationHours { get; set; }
    }
    public class LongTermRecordDto
    {
        public long LongTermTestId { get; set; }
        public long ParameterId { get; set; }
        public decimal Value { get; set; }
        public string? Remarks { get; set; }
    }

    public class TestResultImageDto
    {
        public long Id { get; set; }
        public string FilePath { get; set; } = string.Empty;
        public string FileName { get; set; } = string.Empty;
        public string? Caption { get; set; }
    }
    public class LongTermParsedValue
    {
        public int ParameterId { get; set; }
        public string ParameterName { get; set; }
        public decimal? Value { get; set; }
        public string Remarks { get; set; }
        public DateTime RecordedAt { get; set; }
    }

    public class AddStandaloneParameterDto
    {
        public string ParameterName { get; set; } = string.Empty;
        public string Unit { get; set; } = string.Empty;
        public string? FormulaExpression { get; set; }
        public decimal? SpecMinValue { get; set; }
        public decimal? SpecMaxValue { get; set; }
        public string? AcceptanceCriteria { get; set; }
    }

    public class AddParameterFromMethodDto
    {
        public long SourceTestMethodId { get; set; }
        public long? TestMethodId { get; set; }
        public long ParameterID { get; set; }
    }

    public class MethodParameterForHeaderDto
    {
        public long ParameterID { get; set; }
        public string ParameterName { get; set; } = string.Empty;
        public string Unit { get; set; } = string.Empty;
        public decimal? MinValue { get; set; }
        public decimal? MaxValue { get; set; }
        public decimal? SpecMinValue { get; set; }
        public decimal? SpecMaxValue { get; set; }
        public string? SpecRange { get; set; }
        public string? AcceptanceCriteria { get; set; }
        public string? Equation { get; set; }
        public bool IsAlreadyAdded { get; set; }
        public string? Comment { get; set; }
        public string? SpecificationName { get; set; }
    }

    public class EnvironmentAtTimeDto
    {
        public long HeaderId { get; set; }
        public long? LabRoomId { get; set; }
        public decimal? RoomTemperature { get; set; }
        public decimal? RoomHumidity { get; set; }
        public string? EquipmentIdsJson { get; set; }
        public DateTime? TestStartTime { get; set; }
        public DateTime? TestEndTime { get; set; }
        public string? PerformedByName { get; set; }
        public long? PerformedById { get; set; }
    }

    public class UpdateEnvironmentDto
    {
        public decimal? RoomTemperature { get; set; }
        public decimal? RoomHumidity { get; set; }
        public long? LabRoomId { get; set; }
    }

    public class CalculateParametersResultDto
    {
        public bool Success { get; set; }
        public string Message { get; set; } = string.Empty;
        public int ParametersRecalculated { get; set; }
        public bool? IsOverallPass { get; set; }
        public List<ParameterCalculationResultDto> Parameters { get; set; } = new();
    }

    public class ParameterCalculationResultDto
    {
        public long Id { get; set; }
        public long ParameterID { get; set; }
        public string ParameterName { get; set; } = string.Empty;
        public decimal? Value { get; set; }
        public bool IsCalculated { get; set; }
        public string? ResultStatus { get; set; }
        public bool? IsWithinLimit { get; set; }
    }

    // StartTest response with optional preparation warning
    public class StartTestResponse
    {
        public bool Success { get; set; } = true;
        public string Message { get; set; } = "Test started";
        public bool PreparationWarning { get; set; }
        public string? PreparationStatus { get; set; }
        public string? WarningMessage { get; set; }
        public DateTime? TestStartTime { get; set; }
        public string? PerformedByName { get; set; }
    }

    public class CompleteTestResponse
    {
        public bool Success { get; set; } = true;
        public string Message { get; set; } = "Test completed";
        public DateTime? TestEndTime { get; set; }
        public string? PerformedByName { get; set; }
        public bool? IsOverallPass { get; set; }
        public string OverallResult => IsOverallPass == true ? "PASS" : (IsOverallPass == false ? "FAIL" : "INCOMPLETE");
    }

    public class TestConfigurationValidationResultDto
    {
        public bool IsValid { get; set; } = true;
        public List<string> Errors { get; set; } = new();
        public List<string> Warnings { get; set; } = new();
    }

    // Auto-create headers response with warnings
    public class AutoCreateHeadersResponse
    {
        public bool Success { get; set; } = true;
        public int HeadersCreated { get; set; }
        public List<string> Warnings { get; set; } = new();
    }

    // Phase 5: Verification DTOs
    public class VerificationActionDto
    {
        public string? Comments { get; set; }
    }

    public class PreparationStatusDto
    {
        public bool PreparationRequired { get; set; }
        public bool PreparationRecorded { get; set; }
        public string? PreparationStatus { get; set; }
        public decimal CuttingCharges { get; set; }
        public decimal MachiningCharges { get; set; }
        public List<MachiningChargeLineDto> MachiningBreakdown { get; set; } = new();
        public List<object> Specimens { get; set; } = new();
        public string? CuttingEditUrl { get; set; }
        public string? MachiningEditUrl { get; set; }
    }

    // Phase 6: Unified Price Summary DTOs
    public class UnifiedPriceSummaryDto
    {
        public long SampleId { get; set; }
        public long InwardId { get; set; }
        public decimal CuttingCharges { get; set; }
        public List<CuttingChargeLineDto> CuttingBreakdown { get; set; } = new();
        public decimal MachiningCharges { get; set; }
        public List<MachiningChargeLineDto> MachiningBreakdown { get; set; } = new();
        public decimal OtherPreparationCharges { get; set; }
        public decimal TotalPreparationCharges { get; set; }
        public List<TestChargeLineDto> TestCharges { get; set; } = new();
        public decimal TotalTestCharges { get; set; }
        public decimal GrandTotal { get; set; }
        public string? BillingStatus { get; set; }
    }

    public class CuttingChargeLineDto
    {
        public string CuttingType { get; set; } = string.Empty;
        public string UnitType { get; set; } = string.Empty;
        public decimal Rate { get; set; }
        public int Quantity { get; set; }
        public decimal Total { get; set; }
    }

    public class TestChargeLineDto
    {
        public long HeaderId { get; set; }
        public string TestName { get; set; } = string.Empty;
        public decimal CalculatedPrice { get; set; }
        public decimal? OverridePrice { get; set; }
        public decimal FinalPrice { get; set; }
        public bool IsOverridden { get; set; }
    }

    // Machining Charge DTOs
    public class MachiningChargeItemDto
    {
        public long Id { get; set; }
        public string Description { get; set; } = string.Empty;
        public decimal Amount { get; set; }
        public string? Remark { get; set; }
    }

    public class MachiningChargeLineDto
    {
        public long Id { get; set; }
        public string Description { get; set; } = string.Empty;
        public decimal Amount { get; set; }
        public string? Remark { get; set; }
    }

}
