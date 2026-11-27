using LIMSApi.Data;
using LIMSApi.Dtos;
using LIMSApi.Helpers;
using LIMSApi.Helpers.Enums;
using LIMSApi.Helpers.StatusFlow;
using LIMSApi.Models;
using LIMSApi.Services;
using LIMSApi.Services.Interface;
using LIMSApi.Repositories.Interface;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using MimeKit;
using System.Linq.Dynamic.Core;

namespace LIMSApi.ServiceWORepo
{
    public class TestResultService : ITestResultService
    {
        private readonly LIMSContext _db;
        private readonly FormulaEvaluator _formulaEvaluator;
        private LoggedInUserDTO loggedInUser;
        private readonly IFileUploadService _fileUploadService;
        private readonly IWorkflowService _workflowService;
        private readonly ISampleStatusService _sampleStatusService;
        private readonly Services.Interface.IPriceCalculationService _priceCalculationService;
        private readonly ILogger<TestResultService> _logger;
        private readonly INablScopeValidationService _nablScopeService;
        private readonly IReportAutoGenerationService _reportAutoGenService;
        private readonly ITestLayoutTemplateRepository _layoutRepo;

        public TestResultService(LIMSContext db, FormulaEvaluator formulaEvaluator, IFileUploadService fileUploadService, IWorkflowService workflowService, ISampleStatusService sampleStatusService, Services.Interface.IPriceCalculationService priceCalculationService, ILogger<TestResultService> logger, INablScopeValidationService nablScopeService, IReportAutoGenerationService reportAutoGenService, ITestLayoutTemplateRepository layoutRepo)
        {
            _db = db;
            _formulaEvaluator = formulaEvaluator;
            loggedInUser = LoggedInUserProvider.CurrentUser;
            _fileUploadService = fileUploadService;
            _workflowService = workflowService;
            _sampleStatusService = sampleStatusService;
            _priceCalculationService = priceCalculationService;
            _logger = logger;
            _nablScopeService = nablScopeService;
            _reportAutoGenService = reportAutoGenService;
            _layoutRepo = layoutRepo;
        }


        public async Task<PagedResponse<object>> GetTestingDashboardList(PageFilter filter)
        {
            var allowedStatuses = StatusFilterHelper.GetAllowedStatuses(WorkflowListType.Testing);
            // ----------------------------------------------------------
            // BASE QUERY (Sample → TestResultHeaders → LaboratoryTests)
            // ----------------------------------------------------------
            var query =
                from sample in _db.SampleDetails
                join inward in _db.SampleInwards
                    on sample.InwardID equals inward.ID
                where sample.IsActive
                      && inward.CompanyCode == loggedInUser.CompanyCode && allowedStatuses.Contains(sample.SampleStatus)
                select new
                {
                    sample.ID,
                    sample.SampleNo,
                    InwardId = inward.ID,
                    inward.CaseNo,
                    sample.SampleStatus,
                    CustomerID = inward.CustomerID,
                    CustomerName = inward.Customer != null ? inward.Customer.Name : "",
                    Material = sample.MetalClassificationID != null ? _db.MetalClassificationMasters.Where(x => x.ID == sample.MetalClassificationID.Value).Select(m => m.Name).FirstOrDefault() : string.Empty,
                    Condition = sample.ProductConditionID != null ? _db.ProductConditionMasters.Where(x => x.ID == sample.ProductConditionID.Value).Select(m => m.Name).FirstOrDefault() : string.Empty,
                    sample.ModifiedOn,

                    // Sample-level status list
                    SampleLevelStatus = _db.TestResultHeaders
                        .Where(h => h.SampleID == sample.ID && h.IsActive)
                        .Select(h => h.Status)
                        .ToList(),

                    // All tests for this sample
                    Tests = _db.TestResultHeaders
                        .Where(h => h.SampleID == sample.ID && h.IsActive)
                        .Select(h => new
                        {
                            TestName = _db.LaboratoryTestSubGroups
                                        .Where(sg => sg.ID == h.LaboratoryTestID)
                                        .Select(sg => sg.ReportTestName ?? sg.Name)
                                        .FirstOrDefault()
                                        ?? _db.LaboratoryTestAnalysisTypes
                                        .Where(at => at.ID == h.LaboratoryTestID)
                                        .Select(at => at.Name)
                                        .FirstOrDefault()
                                        ?? _db.LaboratoryTests
                                        .Where(t => t.ID == h.LaboratoryTestID)
                                        .Select(t => t.Name)
                                        .FirstOrDefault(),
                        }).ToList(),

                    HasLongTermTests = _db.LongTermTests
                        .Any(lt => lt.SampleID == sample.ID && lt.IsActive && lt.Status == "Running"),

                };

            // ----------------------------------------------------------
            // APPLY DYNAMIC FILTERS
            // ----------------------------------------------------------
            query = query.AsQueryable().ApplyFilters(filter.Filter);

            // ----------------------------------------------------------
            // SEARCH
            // ----------------------------------------------------------
            if (!string.IsNullOrWhiteSpace(filter.searchTerm))
            {
                var search = filter.searchTerm.Trim();

                query = query.Where(x =>
                    EF.Functions.Like(EF.Property<string>(x, "SampleNo") ?? "", $"%{search}%") ||
                    EF.Functions.Like(EF.Property<string>(x, "CustomerName") ?? "", $"%{search}%") ||
                    EF.Functions.Like(EF.Property<string>(x, "Material") ?? "", $"%{search}%") ||
                    EF.Functions.Like(EF.Property<string>(x, "TestName") ?? "", $"%{search}%") ||
                    x.Tests.Any(t => EF.Functions.Like(t.TestName.ToLower() ?? "", $"%{search}%")) ||
                    EF.Functions.Like(EF.Property<string>(x, "Condition") ?? "", $"%{search}%")
                );
            }

            // ----------------------------------------------------------
            // SORTING
            // ----------------------------------------------------------
            if (!string.IsNullOrWhiteSpace(filter.SortByColumn))
            {
                string order = filter.SortOrder == "asc" ? "ascending" : "descending";
                query = query.OrderBy($"{filter.SortByColumn} {order}");
            }

            // ----------------------------------------------------------
            // TOTAL COUNT
            // ----------------------------------------------------------
            int totalRecords = await query.CountAsync();

            // ----------------------------------------------------------
            // PAGINATION
            // ----------------------------------------------------------
            var data = await query
                .Skip((filter.PageNumber - 1) * filter.PageSize)
                .Take(filter.PageSize)
                .ToListAsync();

            // ----------------------------------------------------------
            // FINAL TRANSFORMATION FOR FRONTEND
            // (Calculate Sample-Level Status)
            // ----------------------------------------------------------
            var result = data.Select(x => new
            {
                x.ID,
                x.SampleNo,
                x.InwardId,
                x.CaseNo,
                x.CustomerID,
                x.CustomerName,
                x.Material,
                x.Condition,

                // Combined Sample Status
                SampleStatus = CalculateSampleStatus(x.SampleLevelStatus),
                // 👇 Flow visibility
                CurrentStageStatus = x.SampleStatus,

                // 👇 Action control
                ActionStatus = ActionStatusResolver.Resolve(WorkflowListType.Testing,x.SampleStatus).ToString(),

                // Test list
                Tests = string.Join(", ", x.Tests.Where(x => x.TestName != null).Select(t => t.TestName).ToList()),

                HasLongTermTests = x.HasLongTermTests,

                // True only when the lab technician can actively perform / update test results
                CanPerformTesting = x.SampleStatus == SampleStatus.REQUEST_APPROVED.ToString()
                    || x.SampleStatus == "UNDER_TESTING"
                    || x.SampleStatus == SampleStatus.TESTING_IN_PROGRESS.ToString()
                    || x.SampleStatus == SampleStatus.TESTING_VERIFICATION_REJECTED.ToString()
            }).ToList<object>();

            return new PagedResponse<object>(
                result,
                totalRecords,
                filter.PageNumber,
                filter.PageSize
            );
        }
        public async Task<List<SavedTestResultGroupDto>> SaveTestResult(TestResultSaveDto dto)
        {
            if (dto == null)
                throw new ArgumentException("Payload cannot be blank.");

            // One entry per saved test (general tests first, then chemical), each with the row IDs in payload order
            var saved = new List<SavedTestResultGroupDto>();
            await using var trx = await _db.Database.BeginTransactionAsync();
            try
            {
                await SaveGroup(dto.SampleId, dto.PlanId, dto.GeneralTests, isChemical: false, saved);
                await SaveGroup(dto.SampleId, dto.PlanId, dto.ChemicalTests, isChemical: true, saved);

                await _db.SaveChangesAsync();

                // Persist NABL scope check results after save
                await PersistNablScopeResults(dto.GeneralTests);
                await PersistNablScopeResults(dto.ChemicalTests);

                await trx.CommitAsync();
                return saved;
            }
            catch (Exception ex)
            {
                await trx.RollbackAsync();
                var msg = ex.Message;
                if (ex.InnerException != null)
                {
                    msg += " | Inner: " + ex.InnerException.Message;
                }
                _logger.LogError(ex, "SaveTestResult failed: {Message}", msg);
                throw new Exception("Error saving test results: " + msg);
            }
        }

        private async Task PersistNablScopeResults(List<TestResultGroupDto> groups)
        {
            if (groups == null) return;

            foreach (var g in groups)
            {
                if (g.HeaderId <= 0) continue;

                try
                {
                    var scopeResults = await _nablScopeService.CheckAllParameters(g.HeaderId);
                    if (!scopeResults.Any()) continue;

                    var header = await _db.TestResultHeaders
                        .Include(h => h.Parameters)
                        .FirstOrDefaultAsync(h => h.ID == g.HeaderId);

                    if (header == null) continue;

                    bool anyInScope = false;
                    bool anyOutOfScope = false;

                    foreach (var scopeResult in scopeResults)
                    {
                        var matchingParams = header.Parameters.Where(p => p.ParameterID == scopeResult.ParameterId).ToList();
                        if (matchingParams.Count == 0) continue;

                        foreach (var param in matchingParams)
                        {
                            param.IsWithinNablScope = scopeResult.ScopeStatus == "WithinScope";
                            param.NablScopeStatus = scopeResult.ScopeStatus;
                            param.LabScopeSpecParamId = scopeResult.LabScopeSpecParamId;
                        }

                        if (scopeResult.ScopeStatus == "WithinScope")
                            anyInScope = true;
                        else if (scopeResult.ScopeStatus == "OutsideScope")
                            anyOutOfScope = true;
                    }

                    // Only parameters configured in Lab Scope Master determine NABL accreditation status;
                    // parameters not configured in Lab Scope Master ("NotAccredited") are neither In Scope nor Out of Scope.
                    header.IsNabl = anyInScope && !anyOutOfScope;
                    await _db.SaveChangesAsync();
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "NABL scope check failed for header {HeaderId} — non-blocking", g.HeaderId);
                }
            }
        }
        private async Task SaveGroup(long sampleId, long planId, List<TestResultGroupDto> groups, bool isChemical, List<SavedTestResultGroupDto>? saved = null)
        {
            if (groups == null) return;

            foreach (var g in groups)
            {
                TestResultHeader header;

                // Load existing header or create new one
                if (g.HeaderId > 0)
                {
                    header = await _db.TestResultHeaders
                        .Include(h => h.Parameters)
                        .FirstOrDefaultAsync(h => h.ID == g.HeaderId)
                        ?? throw new KeyNotFoundException($"Header not found: {g.HeaderId}");

                    // CRITICAL #1: Block saves on finalized tests (Completed is allowed — user can edit before verification)
                    var blockedStatuses = new[] { "Verified", "PendingVerification" };
                    if (blockedStatuses.Contains(header.Status))
                        throw new InvalidOperationException($"Cannot save results — test is in '{header.Status}' status. Reject verification first to make changes.");

                    header.ModifiedBy = loggedInUser.EmployeeID;
                    header.ModifiedOn = DateTime.UtcNow;
                }
                else
                {
                    var (rootLabId, testId) = await ResolveSaveGroupTestIdsAsync(g, isChemical);
                    header = new TestResultHeader
                    {
                        SampleID = sampleId,
                        LaboratoryTestID = rootLabId,
                        TestID = testId,
                        TestPlanID = planId,
                        Status = "In-Progress",
                        CreatedBy = loggedInUser.EmployeeID,
                        CreatedOn = DateTime.UtcNow,
                        CompanyCode = loggedInUser.CompanyCode ?? "LIMS",
                        IsActive = true
                    };

                    _db.TestResultHeaders.Add(header);
                }

                // HIGH #10: Persist equipment selection
                if (!string.IsNullOrEmpty(g.EquipmentIdsJson))
                {
                    header.EquipmentIdsJson = g.EquipmentIdsJson;
                }

                if (!string.IsNullOrEmpty(g.TestPurpose))
                {
                    header.TestPurpose = g.TestPurpose;
                }

                if (g.Remarks != null)
                {
                    header.Remarks = g.Remarks;
                }

                // Execution Layout & Retest Fields (Hybrid Architecture)
                if (g.LayoutTemplateId.HasValue && g.LayoutTemplateId.Value > 0)
                {
                    header.LayoutTemplateId = g.LayoutTemplateId.Value;
                    header.LayoutVersion = g.LayoutVersion;
                    if (!string.IsNullOrEmpty(g.LayoutSnapshotJson))
                        header.LayoutSnapshotJson = g.LayoutSnapshotJson;
                }
                else if (!header.LayoutTemplateId.HasValue || header.LayoutTemplateId <= 0)
                {
                    // Same cascade as the result screen (Published only; Global only if IsGlobalDefault)
                    var resolvedLayout = await _layoutRepo.GetLayoutByTestHierarchy(header.LaboratoryTestID, null, null, null);

                    if (resolvedLayout != null)
                    {
                        header.LayoutTemplateId = resolvedLayout.ID;
                        header.LayoutVersion = resolvedLayout.Version;
                        header.LayoutSnapshotJson = resolvedLayout.LayoutConfigJson;
                    }
                }

                // Specification conditions (left rail): always overwrite so a cleared selection is cleared
                header.SpecDimensionalFactorID = g.SpecDimensionalFactorID;
                header.SpecDimLowerSymbol = g.SpecDimLowerSymbol;
                header.SpecDimLowerValue = g.SpecDimLowerValue;
                header.SpecDimUpperSymbol = g.SpecDimUpperSymbol;
                header.SpecDimUpperValue = g.SpecDimUpperValue;
                header.SpecHeatTreatmentID = g.SpecHeatTreatmentID;
                header.SpecProductConditionID1 = g.SpecProductConditionID1;
                header.SpecProductConditionID2 = g.SpecProductConditionID2;
                header.SpecProductSizeMasterID = g.SpecProductSizeMasterID;
                header.SpecTestCondition = g.SpecTestCondition;
                header.SpecSpecimenOrientationID = g.SpecSpecimenOrientationID;

                if (!string.IsNullOrEmpty(g.ExecutionExtraJson))
                {
                    header.ExecutionExtraJson = g.ExecutionExtraJson;
                }

                if (g.RoomTemperature.HasValue)
                {
                    header.RoomTemperature = g.RoomTemperature;
                }

                if (g.RoomHumidity.HasValue)
                {
                    header.RoomHumidity = g.RoomHumidity;
                }

                if (g.RetestOfHeaderId.HasValue && g.RetestOfHeaderId.Value > 0)
                {
                    header.RetestOfHeaderId = g.RetestOfHeaderId;
                    header.RetestReasonCode = g.RetestReasonCode;
                }

                // Save parameter values.
                // Rows with a known ID are updated. When a row arrives with ID 0 (e.g. newly expanded
                // specimen row on screen), first match an unclaimed existing row for the same
                // (ParameterID, SpecimenIndex) so duplicate specimen rows with null values are never orphaned.
                var savedRows = new List<TestResultParameter>();
                var textResultIds = await LoadTextResultParameterIdsAsync(g.Parameters.Select(x => x.ParameterID));
                foreach (var p in g.Parameters)
                {
                    var targetSpecIdx = p.SpecimenIndex.HasValue ? Math.Max(0, p.SpecimenIndex.Value) : 0;
                    TestResultParameter? param = p.Id > 0
                        ? header.Parameters.FirstOrDefault(x => x.ID == p.Id)
                        : null;
                    if (param == null)
                    {
                        if (p.ParameterID > 0)
                        {
                            param = header.Parameters.FirstOrDefault(x =>
                                !savedRows.Contains(x) &&
                                x.ParameterID == p.ParameterID &&
                                (x.SpecimenIndex ?? 0) == targetSpecIdx);
                        }
                        else if (!string.IsNullOrWhiteSpace(p.ParameterName))
                        {
                            param = header.Parameters.FirstOrDefault(x =>
                                !savedRows.Contains(x) &&
                                x.ParameterID == 0 &&
                                string.Equals(x.ParameterName?.Trim(), p.ParameterName.Trim(), StringComparison.OrdinalIgnoreCase) &&
                                (x.SpecimenIndex ?? 0) == targetSpecIdx);
                        }
                    }
                    bool isExistingRow = param != null;

                    if (param == null)
                    {
                        param = new TestResultParameter
                        {
                            TestResultHeader = header,
                            ParameterID = p.ParameterID,
                            // a row added on the screen is an extra parameter, not part of the planned set
                            IsAdditional = p.IsAdditional ?? false
                        };
                        header.Parameters.Add(param);
                    }
                    savedRows.Add(param);

                    param.ParameterName = p.ParameterName;
                    param.Unit = p.Unit ?? string.Empty;
                    param.Remarks = p.Remarks;
                    param.MinValue = p.MinValue;
                    param.MaxValue = p.MaxValue;
                    if (p.SpecFieldsSent == true)
                    {
                        // keep what the screen applied: the line, its limits and its wording (NABL traceability)
                        param.SpecificationLineID = p.SpecificationLineID;
                        param.SpecMinValue = p.SpecMinValue;
                        param.SpecMaxValue = p.SpecMaxValue;
                        param.AcceptanceCriteria = string.IsNullOrWhiteSpace(p.AcceptanceCriteria) ? null : p.AcceptanceCriteria;
                    }
                    param.IsBillable = p.IsBillable ?? true;
                    param.IsReportable = p.IsReportable ?? true;
                    param.ReportableOverrideReason = p.ReportableOverrideReason;
                    if (p.FormulaVersion.HasValue)
                    {
                        param.FormulaVersion = p.FormulaVersion.Value;
                    }

                    param.DecimalPrecision = p.DecimalPrecision;
                    param.ConversionFactor = p.ConversionFactor;
                    param.ConvertedValue = p.ConvertedValue;
                    param.SelectedUnit = p.SelectedUnit;
                    param.TestMethodUsed = p.TestMethodUsed;
                    if (p.SpecimenIndex.HasValue)
                    {
                        param.SpecimenIndex = Math.Max(0, p.SpecimenIndex.Value);
                    }

                    // Audit parameter value change
                    var newVal = p.Value.HasValue ? Convert.ToDecimal(p.Value) : (decimal?)null;
                    if (isExistingRow && param.Value != newVal)
                    {
                        await LogAuditInternalAsync(header.ID, "TestResultParameter", param.ID, "Value", param.Value?.ToString(), newVal?.ToString(), p.Remarks);
                    }

                    // CRITICAL #3: Allow value==0 (valid for chemical trace elements)
                    // Only block null values for completed tests, not zero
                    var lowerParamName = (param.ParameterName ?? p.ParameterName ?? string.Empty).Trim().ToLowerInvariant();
                    bool isTextParam = (param.ParameterType != null && (param.ParameterType.Equals("Qualitative", StringComparison.OrdinalIgnoreCase) || param.ParameterType.Equals("Reported", StringComparison.OrdinalIgnoreCase)))
                        || textResultIds.Contains(param.ParameterID)
                        || param.ParameterID == 0
                        || lowerParamName.Contains("specimen type")
                        || lowerParamName.Contains("type of specimen")
                        || lowerParamName.Contains("specimen size")
                        || lowerParamName.Contains("size of specimen")
                        || lowerParamName.Contains("location of fracture");
                    if (header.Status == "Completed" && (isTextParam ? (p.Value == null && string.IsNullOrWhiteSpace(p.Remarks) && string.IsNullOrWhiteSpace(param.ResultStatus)) : p.Value == null))
                        throw new InvalidOperationException($"Parameter '{p.ParameterName}' must have a value after test completion.");

                    param.Value = newVal;

                    // Save formula expression if provided
                    if (!string.IsNullOrWhiteSpace(p.Formula))
                    {
                        param.FormulaExpression = p.Formula;
                    }
                }

                // Rows the user removed on the screen (specimen count lowered / row removed).
                // Empty rows are deleted; a row with a value or remarks only when the user confirmed it (DiscardedParameterIds, old value audited); a row with readings never.
                if (g.RemovedParameterIds != null && g.RemovedParameterIds.Count > 0 && header.ID > 0)
                {
                    var sentIds = g.Parameters.Where(x => x.Id > 0).Select(x => x.Id).ToHashSet();
                    var toRemove = header.Parameters
                        .Where(x => x.ID > 0 && g.RemovedParameterIds.Contains(x.ID) && !sentIds.Contains(x.ID))
                        .ToList();
                    if (toRemove.Count > 0)
                    {
                        var removeIds = toRemove.Select(x => x.ID).ToList();
                        var idsWithReadings = await _db.TestResultReadings
                            .Where(r => r.TestResultParameterID.HasValue && removeIds.Contains(r.TestResultParameterID.Value))
                            .Select(r => r.TestResultParameterID!.Value)
                            .Distinct()
                            .ToListAsync();
                        foreach (var row in toRemove)
                        {
                            var discarded = g.DiscardedParameterIds != null && g.DiscardedParameterIds.Contains(row.ID);
                            if (idsWithReadings.Contains(row.ID) || (!discarded && (row.Value != null || !string.IsNullOrWhiteSpace(row.Remarks))))
                                throw new InvalidOperationException($"'{row.ParameterName}' has a recorded value and cannot be removed. Clear the value first.");
                        }
                        foreach (var row in toRemove)
                        {
                            var held = row.Value != null ? $"{row.ParameterName} = {row.Value}" : (!string.IsNullOrWhiteSpace(row.Remarks) ? $"{row.ParameterName}: {row.Remarks}" : row.ParameterName);
                            await LogAuditInternalAsync(header.ID, "TestResultParameter", row.ID, "Removed", held, null, $"Specimen {(row.SpecimenIndex ?? 0) + 1} row removed on result entry");
                            header.Parameters.Remove(row);
                            _db.TestResultParameters.Remove(row);
                        }
                    }
                }

                // HIGH #12: Flush changes before recalculation so it sees latest values
                await _db.SaveChangesAsync();

                // New rows have their IDs now; report them in payload order
                saved?.Add(new SavedTestResultGroupDto
                {
                    HeaderId = header.ID,
                    ParameterIds = savedRows.Select(r => r.ID).ToList()
                });

                // Synchronize hybrid child collections
                if (g.Readings != null)
                {
                    await SyncReadingsAsync(header.ID, g.Readings);
                }
                if (g.Locations != null)
                {
                    await SyncLocationsAsync(header.ID, g.Locations);
                }
                if (g.TraversePoints != null)
                {
                    await SyncTraversePointsAsync(header.ID, g.TraversePoints);
                }
                if (g.Checklist != null)
                {
                    await SyncChecklistItemsAsync(header.ID, g.Checklist);
                }
                if (g.Observations != null)
                {
                    await SyncObservationsAsync(header.ID, g.Observations);
                }

                await _db.SaveChangesAsync();

                // Run calculations on current header
                await RecalculateAllParameters(header.ID);
            }
        }
        private async Task RecalculateAllParameters(long headerId)
        {
            var header = await _db.TestResultHeaders
                .Include(h => h.Parameters)
                .FirstAsync(h => h.ID == headerId);

            // Build dictionary for formula vars with symbols and names for metallurgical formulas
            var vars = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);

            var allParamIds = header.Parameters.Select(p => p.ParameterID).Distinct().ToList();
            var paramEntities = await _db.ParameterMasters
                .Where(p => allParamIds.Contains(p.ID))
                .ToDictionaryAsync(p => p.ID, p => p);

            foreach (var x in header.Parameters.Where(x => x.Value.HasValue))
            {
                double val = (double)x.Value.Value;
                vars[$"P{x.ParameterID}"] = val;
                if (!string.IsNullOrWhiteSpace(x.ParameterName))
                    vars[x.ParameterName.Trim()] = val;

                if (paramEntities.TryGetValue(x.ParameterID, out var pe))
                {
                    if (!string.IsNullOrWhiteSpace(pe.Symbol))
                    {
                        vars[pe.Symbol.Trim()] = val;
                        vars[$"%{pe.Symbol.Trim()}"] = val;
                    }
                    if (!string.IsNullOrWhiteSpace(pe.Name))
                        vars[pe.Name.Trim()] = val;
                }
            }

            bool changed = true;
            int loopGuard = 0;

            // --------------------------------------------------------------------
            // CASCADE CALCULATION LOOP
            // keeps recalculating until no further formulas update
            // --------------------------------------------------------------------
            while (changed && loopGuard < 10)
            {
                changed = false;
                loopGuard++;

                foreach (var param in header.Parameters)
                {
                    // Use FormulaExpression first, fallback to Formula
                    string formulaToUse = !string.IsNullOrWhiteSpace(param.FormulaExpression)
                        ? param.FormulaExpression
                        : param.Formula;

                    if (!string.IsNullOrWhiteSpace(formulaToUse))
                    {
                        try
                        {
                            // Only evaluate when all required inputs exist
                            double? result = _formulaEvaluator.Evaluate(formulaToUse, vars);

                            if (result.HasValue)
                            {
                                decimal newValue = Math.Round((decimal)result.Value, 4);

                                if (param.Value != newValue)
                                {
                                    param.Value = newValue;
                                    param.IsCalculated = true;
                                    changed = true;

                                    // update dictionary for next dependencies
                                    vars[$"P{param.ParameterID}"] = (double)newValue;
                                    if (!string.IsNullOrWhiteSpace(param.ParameterName))
                                        vars[param.ParameterName.Trim()] = (double)newValue;
                                    if (paramEntities.TryGetValue(param.ParameterID, out var pe))
                                    {
                                        if (!string.IsNullOrWhiteSpace(pe.Symbol))
                                        {
                                            vars[pe.Symbol.Trim()] = (double)newValue;
                                            vars[$"%{pe.Symbol.Trim()}"] = (double)newValue;
                                        }
                                        if (!string.IsNullOrWhiteSpace(pe.Name))
                                            vars[pe.Name.Trim()] = (double)newValue;
                                    }
                                }
                            }
                        }
                        catch
                        {
                            param.IsCalculated = false;
                        }
                    }

                    // ----------------------------------------------
                    // RANGE CHECK (use SpecMinValue/SpecMaxValue with fallback to MinValue/MaxValue)
                    // Apply ConversionFactor for comparison (e.g., unit conversion)
                    // ----------------------------------------------
                    decimal? specMin = param.SpecMinValue ?? param.MinValue;
                    decimal? specMax = param.SpecMaxValue ?? param.MaxValue;

                    // Apply conversion factor before range check (matches frontend behavior)
                    var compareValue = param.Value.HasValue
                        ? Math.Round(param.Value.Value * param.ConversionFactor, param.DecimalPrecision, MidpointRounding.AwayFromZero)
                        : param.Value;

                    string resultStatus = _formulaEvaluator.DetermineResultStatus(compareValue, specMin, specMax);
                    if (resultStatus != null)
                    {
                        param.ResultStatus = resultStatus;
                        param.IsWithinLimit = resultStatus != "Fail";
                    }
                    else if (param.MinValue != null || param.MaxValue != null)
                    {
                        if (param.Value != null)
                        {
                            bool withinMin = param.MinValue == null || param.Value >= param.MinValue;
                            bool withinMax = param.MaxValue == null || param.Value <= param.MaxValue;
                            param.IsWithinLimit = withinMin && withinMax;
                            param.ResultStatus = param.IsWithinLimit == true ? "Pass" : "Fail";
                        }
                        else
                        {
                            param.IsWithinLimit = null;
                            param.ResultStatus = null;
                        }
                    }
                }
            }

            // --------------------------------------------------------------------
            // MOU GUARD BAND (Step 16) — only when DecisionRule = "With MOU consideration"
            // Shrinks acceptance range by ExpandedUncertainty: specMin+U ≤ value ≤ specMax-U
            // --------------------------------------------------------------------
            var decisionRule = await _db.SampleDetails
                .Where(s => s.ID == header.SampleID)
                .Join(_db.SampleInwards, s => s.InwardID, i => i.ID, (s, i) => i.DecisionRule)
                .FirstOrDefaultAsync();

            if (decisionRule == "With MOU consideration")
            {
                foreach (var param in header.Parameters)
                {
                    if (param.ExpandedUncertainty.HasValue && param.Value.HasValue)
                    {
                        decimal u = param.ExpandedUncertainty.Value;
                        decimal? specMin = param.SpecMinValue ?? param.MinValue;
                        decimal? specMax = param.SpecMaxValue ?? param.MaxValue;

                        if (specMin.HasValue && specMax.HasValue)
                        {
                            bool withinMin = param.Value.Value >= (specMin.Value + u);
                            bool withinMax = param.Value.Value <= (specMax.Value - u);
                            param.IsWithinLimit = withinMin && withinMax;
                            param.ResultStatus = param.IsWithinLimit == true ? "Pass" : "Fail";
                        }
                    }
                }
            }

            // --------------------------------------------------------------------
            // FINAL OVERALL PASS / FAIL
            // --------------------------------------------------------------------
            header.IsOverallPass = EvaluateOverallPass(header);
        }
        private bool EvaluateOverallPass(TestResultHeader header)
        {
            foreach (var p in header.Parameters)
            {
                // chemical fail
                if (p.IsWithinLimit == false)
                    return false;

                // mechanical fail condition (optional)
                if (!string.IsNullOrWhiteSpace(p.Formula) && p.Value == null)
                    return false;
            }

            return true;
        }

        // =====================================================================
        //  GET HEADER + PARAMETERS
        // =====================================================================
        public async Task<TestResultHeader> GetHeaderAsync(long headerId)
        {
            return await _db.TestResultHeaders
                .Include(h => h.Parameters)
                .FirstOrDefaultAsync(h => h.ID == headerId);
        }

        // =====================================================================
        //  UPDATE PARAMETER (Mechanical + Chemical)
        // =====================================================================
        public async Task<object> UpdateParameterAsync(long headerId, long paramId, TestResultParameterDto update)
        {
            var param = await _db.TestResultParameters
                .FirstOrDefaultAsync(x => x.ParameterID == paramId && x.TestResultHeaderID == headerId);

            if (param == null)
                throw new Exception("Parameter not found.");

            param.Value = update.Value != null ? Convert.ToDecimal(update.Value) : null;
            param.Remarks = update.Remarks;

            await RecalculateAllParameters(headerId);
            await _db.SaveChangesAsync();

            return new { Success = true };
        }

        // =====================================================================
        //  COMPLETE TEST RESULT (Evaluate Overall Pass/Fail)
        // =====================================================================
        public async Task CompleteHeaderAsync(long headerId, long userId)
        {
            var header = await _db.TestResultHeaders
                .Include(h => h.Parameters)
                .FirstOrDefaultAsync(h => h.ID == headerId);

            if (header == null)
                throw new Exception("Header not found.");

            // -----------------------------------------------------------------
            // 1. Check missing values
            // -----------------------------------------------------------------
            var missing = header.Parameters
                .Where(x =>
                    x.Value == null || x.Value == 0
                ).ToList();

            if (missing.Any())
                throw new Exception("All parameters must have values greater than 0 before completion.");

            // -----------------------------------------------------------------
            // 2. Calculate Overall Pass/Fail
            // -----------------------------------------------------------------
            bool allPass = true;

            foreach (var p in header.Parameters)
            {
                if (p.MinValue != null || p.MaxValue != null)
                {
                    if (p.IsWithinLimit == false)
                        allPass = false;
                }
            }

            header.IsOverallPass = allPass;
            header.Status = "Completed";

            await _db.SaveChangesAsync();
        }



       

        

        // inside TestResultService

        public async Task<object?> GetSampleDetailsForResult(long sampleId)
        {
            // load sample + testplans + minimal inward header
            var sample = await _db.SampleDetails
                .Where(s => s.ID == sampleId && s.SampleInward!.CompanyCode == loggedInUser.CompanyCode)
                .Include(s => s.SampleInward)
                    .ThenInclude(c => c!.Customer)
                .Include(s => s.SampleInward)
                    .ThenInclude(c => c!.PurchaseOrder)
                .Include(s => s.ProductMaster)
                .Include(s => s.ProductSizeMaster)
                .Include(s => s.AdditionalDetails)
                .Include(s => s.ProductCondition)
                    .ThenInclude(pc => pc!.LinkedHeatTreatment)
                .Include(s => s.SpecimenOrientation)
                .Include(s => s.ProductForm)
                .Include(s => s.TestPlans)
                    .ThenInclude(tp => tp.GeneralTests)
                        .ThenInclude(gt => gt.Methods)
                .Include(s => s.TestPlans)
                    .ThenInclude(tp => tp.ChemicalTests)
                        .ThenInclude(ct => ct.Elements)
                .Include(s => s.TestPlans)
                    .ThenInclude(tp => tp.ChemicalTests)
                        .ThenInclude(ct => ct.Methods)
                .Include(s => s.TestPlans)
                    .ThenInclude(tp => tp.ChemicalTests)
                        .ThenInclude(ct => ct.TestTypes)
                .AsSplitQuery()
                .FirstOrDefaultAsync();

            if (sample == null) return null;

            var inward = sample.SampleInward;

            // Resolve real ReportFormat for the sample
            ReportFormat? resolvedReportFormat = null;
            var sampleMethodIds = sample.TestPlans
                .SelectMany(tp => tp.GeneralTests.SelectMany(gt => gt.Methods.Select(m => m.StandardID)))
                .Concat(sample.TestPlans.SelectMany(tp => tp.ChemicalTests.SelectMany(ct => ct.Methods.Where(m => m.TestMethodSpecificationID.HasValue).Select(m => m.TestMethodSpecificationID!.Value))))
                .Where(id => id > 0)
                .Distinct()
                .ToList();

            if (sampleMethodIds.Any())
            {
                resolvedReportFormat = await _db.ReportFormatMappings
                    .Where(m => m.IsActive && m.TestMethodID.HasValue && sampleMethodIds.Contains(m.TestMethodID.Value))
                    .Select(m => m.ReportFormat)
                    .FirstOrDefaultAsync(f => f != null && f.IsActive);
            }

            if (resolvedReportFormat == null)
            {
                var sampleLabTestIds = sample.TestPlans
                    .SelectMany(tp => tp.GeneralTests.SelectMany(gt => gt.Methods.Select(m => m.LaboratoryTestID)))
                    .Where(id => id > 0)
                    .Distinct()
                    .ToList();

                if (sampleLabTestIds.Any())
                {
                    resolvedReportFormat = await _db.ReportFormatMappings
                        .Where(m => m.IsActive && m.LaboratoryTestID.HasValue && sampleLabTestIds.Contains(m.LaboratoryTestID.Value))
                        .Select(m => m.ReportFormat)
                        .FirstOrDefaultAsync(f => f != null && f.IsActive);
                }
            }

            if (resolvedReportFormat == null)
            {
                resolvedReportFormat = await _db.ReportFormats
                    .FirstOrDefaultAsync(f => f.IsDefault && f.IsActive)
                    ?? await _db.ReportFormats.FirstOrDefaultAsync(f => f.IsActive);
            }

            long? resolvedReportFormatId = resolvedReportFormat?.ID;
            string resolvedReportFormatName = resolvedReportFormat?.FormatName ?? "Standard Laboratory Report";

            // Resolve real Specimen Preparation
            var prepRecord = await _db.SamplePreparations
                .FirstOrDefaultAsync(sp => sp.SampleID == sampleId && sp.IsActive);

            string prepDescription;
            long? prepId = prepRecord?.ID;
            if (prepRecord != null)
            {
                prepDescription = !string.IsNullOrWhiteSpace(prepRecord.PreparationMethod)
                    ? prepRecord.PreparationMethod
                    : (prepRecord.Status == "Completed" ? "Preparation Completed" : $"Preparation {prepRecord.Status}");
            }
            else
            {
                var prepRequired = sample.TestPlans.Any(tp =>
                    tp.GeneralTests.Any(gt => gt.Methods.Any(m => !m.Cancel && m.PreparationRequired)) ||
                    tp.ChemicalTests.Any(ct => ct.Methods.Any(m => !m.Cancel && m.PreparationRequired)));

                var hasMachiningOrCutting = await _db.MachiningChargeItems.AnyAsync(m => m.SampleID == sampleId && m.IsActive)
                    || await _db.CuttingChargeSamples.AnyAsync(s => s.SampleID == sampleId);

                prepDescription = (prepRequired || hasMachiningOrCutting)
                    ? "Preparation Required"
                    : "Direct Testing (No Prep Required)";
            }

            // Resolve truthful Sampling description
            string samplingDescription;
            if (!string.IsNullOrWhiteSpace(sample.TestInstructions))
            {
                samplingDescription = sample.TestInstructions;
            }
            else if (!string.IsNullOrWhiteSpace(inward?.SampleReceiptNote))
            {
                samplingDescription = inward.SampleReceiptNote;
            }
            else if (!string.IsNullOrWhiteSpace(sample.Specimen))
            {
                samplingDescription = sample.Specimen;
            }
            else
            {
                samplingDescription = "Customer Supplied (As Received)";
            }

            // Resolve truthful Sample Type (ProductForm -> ProductMaster -> ProductCondition -> Details -> Specimen -> Customer Supplied)
            string truthfulSampleType = !string.IsNullOrWhiteSpace(sample.ProductForm?.Name)
                ? sample.ProductForm.Name
                : (!string.IsNullOrWhiteSpace(sample.ProductMaster?.ProductName)
                    ? sample.ProductMaster.ProductName
                    : (!string.IsNullOrWhiteSpace(sample.ProductCondition?.Name)
                        ? sample.ProductCondition.Name
                        : (!string.IsNullOrWhiteSpace(sample.Details)
                            ? sample.Details
                            : (!string.IsNullOrWhiteSpace(sample.Specimen)
                                ? sample.Specimen
                                : "Customer Supplied Sample"))));

            // Pre-load SOP document filepaths for sample test methods
            var methodSopMap = new Dictionary<long, string?>();
            if (sampleMethodIds.Any())
            {
                var specVersions = await _db.TestMethodSpecificationVersions
                    .Where(v => sampleMethodIds.Contains(v.TestMethodSpecificationID) || sampleMethodIds.Contains(v.ID))
                    .Select(v => new { v.TestMethodSpecificationID, v.ID, v.StandardFilePath, v.IsDefault })
                    .ToListAsync();

                foreach (var mId in sampleMethodIds)
                {
                    var match = specVersions.FirstOrDefault(v => v.ID == mId && !string.IsNullOrWhiteSpace(v.StandardFilePath))
                        ?? specVersions.FirstOrDefault(v => v.TestMethodSpecificationID == mId && v.IsDefault && !string.IsNullOrWhiteSpace(v.StandardFilePath))
                        ?? specVersions.FirstOrDefault(v => v.TestMethodSpecificationID == mId && !string.IsNullOrWhiteSpace(v.StandardFilePath));
                    if (match != null)
                    {
                        methodSopMap[mId] = match.StandardFilePath;
                    }
                }
            }

            // Pre-load parameter master metadata (InputType, DropdownOptions, DecimalPrecision, Formula)
            var allHeaderParamIds = await _db.TestResultParameters
                .Where(p => _db.TestResultHeaders.Any(h => h.SampleID == sampleId && h.ID == p.TestResultHeaderID))
                .Select(p => p.ParameterID)
                .Distinct()
                .ToListAsync();

            var paramMasterDict = await _db.ParameterMasters
                .Include(pm => pm.DropdownOptions)
                .Where(pm => allHeaderParamIds.Contains(pm.ID))
                .ToDictionaryAsync(pm => pm.ID);

            async Task<ParameterMaster?> GetOrFetchParamMaster(long paramId)
            {
                if (paramMasterDict.TryGetValue(paramId, out var pm)) return pm;
                var fetched = await _db.ParameterMasters.Include(p => p.DropdownOptions).FirstOrDefaultAsync(p => p.ID == paramId);
                if (fetched != null) paramMasterDict[paramId] = fetched;
                return fetched;
            }

            var resultPlans = new List<object>();

            foreach (var plan in sample.TestPlans)
            {
                // ---- GENERAL TESTS ----
                var generalTests = new List<object>();
                foreach (var gt in plan.GeneralTests)
                {
                    // Collect specification IDs for on-demand header creation
                    var specIds = new List<long>();
                    if (gt.Specification1.HasValue && gt.Specification1.Value > 0) specIds.Add(gt.Specification1.Value);
                    if (gt.Specification2.HasValue && gt.Specification2.Value > 0) specIds.Add(gt.Specification2.Value);

                    // Cache spec names (shared across all methods in this GeneralTest)
                    var spec1Name = gt.Specification1.HasValue ? await GetSpecificationNameWithGrade(gt.Specification1.Value) : string.Empty;
                    var spec2Name = gt.Specification2.HasValue ? await GetSpecificationNameWithGrade(gt.Specification2.Value) : string.Empty;

                    // Cache standard names per method
                    var standardNameCache = new Dictionary<long, string?>();

                    foreach (var method in gt.Methods)
                    {
                        var labTestId = method.LaboratoryTestID;
                        var rootLabTestId = await ResolveRootFromGeneralMethodAsync(labTestId);

                        // Fetch ALL headers for this method (supports Qty > 1). Older headers may carry the sub-group id
                        // as LaboratoryTestID; the TestID check keeps another test with the same number out.
                        var headers = await _db.TestResultHeaders
                            .Include(h => h.Parameters)
                            .Include(i => i.Images)
                            .Where(h =>
                                h.SampleID == sampleId &&
                                h.TestPlanID == plan.ID &&
                                (h.LaboratoryTestID == rootLabTestId || h.LaboratoryTestID == labTestId) &&
                                (h.TestID == null || h.TestID == labTestId))
                            .OrderBy(h => h.SequenceNo)
                            .ToListAsync();

                        var quantity = method.Quantity > 0 ? method.Quantity : 1;

                        // Ensure existing headers have TestID set
                        foreach (var h in headers)
                        {
                            if (h.TestID == null && labTestId > 0)
                            {
                                h.TestID = labTestId;
                            }
                        }

                        // Collapse legacy unentered duplicate headers into the single canonical header (L8.1: 1 Planned Test Row = 1 TestResultHeader)
                        if (headers.Count > 1)
                        {
                            var duplicatePending = headers.Skip(1)
                                .Where(h => (h.Status == "Pending" || h.Status == "Under Testing")
                                         && h.Parameters.All(p => p.Value == null && string.IsNullOrEmpty(p.Remarks))
                                         && !h.Images.Any())
                                .ToList();
                            if (duplicatePending.Any())
                            {
                                foreach (var dup in duplicatePending)
                                {
                                    if (dup.Parameters.Any())
                                        _db.TestResultParameters.RemoveRange(dup.Parameters);
                                    _db.TestResultHeaders.Remove(dup);
                                    headers.Remove(dup);
                                }
                                await _db.SaveChangesAsync();
                            }
                        }

                        // On-demand: create 1 TestResultHeader per planned method row and clone specimen parameters 0..quantity-1
                        if (!headers.Any())
                        {
                            var parameters = await BuildMechanicalParametersAsync(labTestId, specIds, new List<string>());
                            var maxSeq = await _db.TestResultHeaders
                                .Where(h => h.SampleID == sampleId && h.LaboratoryTestID == rootLabTestId && h.TestPlanID == plan.ID)
                                .Select(h => (int?)h.SequenceNo)
                                .MaxAsync() ?? 0;

                            var newHeader = new TestResultHeader
                            {
                                SampleID = sampleId,
                                LaboratoryTestID = rootLabTestId,
                                TestID = labTestId,
                                TestPlanID = plan.ID,
                                SequenceNo = maxSeq + 1,
                                CreatedBy = loggedInUser.EmployeeID,
                                CreatedOn = DateTime.UtcNow,
                                Status = "Pending"
                            };
                            for (int s = 0; s < quantity; s++)
                            {
                                foreach (var p in parameters)
                                {
                                    newHeader.Parameters.Add(new TestResultParameter
                                    {
                                        ParameterID = p.ParameterID,
                                        ParameterName = p.ParameterName,
                                        Unit = p.Unit ?? string.Empty,
                                        Value = null,
                                        Formula = p.Formula,
                                        FormulaExpression = p.Formula,
                                        IsCalculated = p.IsCalculated,
                                        IsAdditional = false,
                                        MinValue = p.MinValue,
                                        MaxValue = p.MaxValue,
                                        SpecMinValue = p.SpecMinValue,
                                        SpecMaxValue = p.SpecMaxValue,
                                        AcceptanceCriteria = p.AcceptanceCriteria,
                                        SpecificationLineID = p.SpecificationLineID,
                                        ParameterType = p.ParameterType,
                                        DecimalPrecision = p.DecimalPrecision,
                                        IsReportable = p.IsReportable,
                                        SpecimenIndex = s
                                    });
                                }
                            }
                            _db.TestResultHeaders.Add(newHeader);
                            headers.Add(newHeader);
                            await _db.SaveChangesAsync();
                        }

                        // Populate parameters on existing empty or mismatched headers if needed
                        var anyParamsAdded = false;
                        foreach (var header in headers)
                        {
                            var needsRepopulation = !header.Parameters.Any();

                            // Auto-heal: If existing pending header has parameters with all null values,
                            // verify that its parameters actually belong to this laboratory test.
                            // If they belong to a different test (e.g. Tensile parameters on a Hardness header), re-sync!
                            if (!needsRepopulation && header.Status == "Pending" && header.Parameters.All(p => p.Value == null))
                            {
                                var currentParamIds = header.Parameters.Select(p => p.ParameterID).ToHashSet();
                                var expectedParams = await BuildMechanicalParametersAsync(labTestId, specIds, new List<string>());
                                var expectedParamIds = expectedParams.Select(p => p.ParameterID).ToHashSet();

                                if (expectedParamIds.Any() && !currentParamIds.Intersect(expectedParamIds).Any())
                                {
                                    _db.TestResultParameters.RemoveRange(header.Parameters);
                                    header.Parameters.Clear();
                                    needsRepopulation = true;
                                }
                            }

                            if (needsRepopulation)
                            {
                                var parameters = await BuildMechanicalParametersAsync(labTestId, specIds, new List<string>());
                                for (int s = 0; s < quantity; s++)
                                {
                                    foreach (var p in parameters)
                                    {
                                        header.Parameters.Add(new TestResultParameter
                                        {
                                            ParameterID = p.ParameterID,
                                            ParameterName = p.ParameterName,
                                            Unit = p.Unit ?? string.Empty,
                                            Value = null,
                                            Formula = p.Formula,
                                            FormulaExpression = p.Formula,
                                            IsCalculated = p.IsCalculated,
                                            IsAdditional = false,
                                            MinValue = p.MinValue,
                                            MaxValue = p.MaxValue,
                                            SpecMinValue = p.SpecMinValue,
                                            SpecMaxValue = p.SpecMaxValue,
                                            AcceptanceCriteria = p.AcceptanceCriteria,
                                            SpecificationLineID = p.SpecificationLineID,
                                            ParameterType = p.ParameterType,
                                            DecimalPrecision = p.DecimalPrecision,
                                            IsReportable = p.IsReportable,
                                            SpecimenIndex = s
                                        });
                                    }
                                }
                                anyParamsAdded = true;
                            }
                            else if (headers.Count == 1 && quantity > 1 && header.Parameters.Any())
                            {
                                foreach (var existingParam in header.Parameters.Where(p => p.SpecimenIndex == null))
                                {
                                    existingParam.SpecimenIndex = 0;
                                    anyParamsAdded = true;
                                }
                                var currentMaxSpec = header.Parameters.Max(p => p.SpecimenIndex ?? 0) + 1;
                                if (quantity > currentMaxSpec && (header.Status == "Pending" || header.Status == "Under Testing"))
                                {
                                    var parameters = await BuildMechanicalParametersAsync(labTestId, specIds, new List<string>());
                                    for (int s = currentMaxSpec; s < quantity; s++)
                                    {
                                        foreach (var p in parameters)
                                        {
                                            header.Parameters.Add(new TestResultParameter
                                            {
                                                ParameterID = p.ParameterID,
                                                ParameterName = p.ParameterName,
                                                Unit = p.Unit ?? string.Empty,
                                                Value = null,
                                                Formula = p.Formula,
                                                FormulaExpression = p.Formula,
                                                IsCalculated = p.IsCalculated,
                                                IsAdditional = false,
                                                MinValue = p.MinValue,
                                                MaxValue = p.MaxValue,
                                                SpecMinValue = p.SpecMinValue,
                                                SpecMaxValue = p.SpecMaxValue,
                                                AcceptanceCriteria = p.AcceptanceCriteria,
                                                SpecificationLineID = p.SpecificationLineID,
                                                ParameterType = p.ParameterType,
                                                DecimalPrecision = p.DecimalPrecision,
                                                IsReportable = p.IsReportable,
                                                SpecimenIndex = s
                                            });
                                        }
                                    }
                                    anyParamsAdded = true;
                                }
                            }
                        }
                        if (anyParamsAdded)
                        {
                            await _db.SaveChangesAsync();
                        }

                        // Fallback: if still no headers (unlikely)
                        if (!headers.Any())
                        {
                            var fallback = await AutoCreateHeaderForLabTestAsync(sampleId, plan.ID, labTestId);
                            headers = new List<TestResultHeader> { fallback };
                        }

                        // Cache lab test name (avoid N+1)
                        var labTestName = labTestId > 0
                            ? ((await _db.LaboratoryTestSubGroups.Where(sg => sg.ID == labTestId).Select(sg => sg.ReportTestName ?? sg.Name).FirstOrDefaultAsync())
                               ?? (await _db.LaboratoryTests.Where(t => t.ID == labTestId).Select(t => t.Name).FirstOrDefaultAsync())
                               ?? (await _db.LaboratoryTestAnalysisTypes.Where(at => at.ID == labTestId).Select(at => at.Name).FirstOrDefaultAsync())
                               ?? "General Test")
                            : "General Test";

                        // totalSpecimens = max of plan qty and actual header count (handles replan qty decrease)
                        var totalSpecimens = Math.Max(quantity, headers.Count);

                        // Emit one entry per header (each specimen is a separate entry)
                        foreach (var header in headers)
                        {
                            header.CertificateNo = inward?.CaseNo;
                            var paramDtos = new List<object>();
                            foreach (var p in header.Parameters.OrderBy(x => x.ID))
                            {
                                var pm = await GetOrFetchParamMaster(p.ParameterID);
                                var isCalc = p.IsCalculated || (pm != null && pm.IsCalculated) || !string.IsNullOrWhiteSpace(p.Formula) || !string.IsNullOrWhiteSpace(pm?.Formula);
                                var inputType = pm?.InputType ?? (p.ParameterType == "Qualitative" ? "Text" : "Decimal");
                                var dropdownOpts = pm?.DropdownOptions?.Where(o => o.IsActive).OrderBy(o => o.DisplayOrder).Select(o => new { displayText = o.DisplayText, value = o.Value, isDefault = o.IsDefault }).ToList() ?? new();
                                var formulaExpr = !string.IsNullOrWhiteSpace(p.Formula) ? p.Formula : pm?.Formula;
                                var formulaDisplay = !string.IsNullOrWhiteSpace(pm?.FormulaDisplay) ? pm.FormulaDisplay : null;

                                paramDtos.Add(new
                                {
                                    p.ID,
                                    p.ParameterID,
                                    p.ParameterName,
                                    unit = p.Unit,
                                    value = p.Value,
                                    minValue = p.MinValue,
                                    maxValue = p.MaxValue,
                                    specMinValue = p.SpecMinValue ?? p.MinValue,
                                    specMaxValue = p.SpecMaxValue ?? p.MaxValue,
                                    acceptanceCriteria = p.AcceptanceCriteria,
                                    p.Remarks,
                                    formulaExpression = formulaExpr,
                                    formulaDisplay = formulaDisplay,
                                    isCalculated = isCalc,
                                    p.SpecificationLineID,
                                    p.IsAdditional,
                                    isBillable = p.IsBillable,
                                    isReportable = p.IsReportable,
                                    reportableOverrideReason = p.ReportableOverrideReason,
                                    formulaVersion = p.FormulaVersion,
                                    specimenIndex = p.SpecimenIndex,
                                    isWithinLimit = p.IsWithinLimit,
                                    resultStatus = p.ResultStatus,
                                    isStandalone = p.IsStandalone,
                                    sourceTestMethodId = p.SourceTestMethodId,
                                    parameterType = p.ParameterType ?? pm?.ParameterType ?? "",
                                    testMethodUsed = !string.IsNullOrWhiteSpace(p.TestMethodUsed) ? p.TestMethodUsed : (method.StandardID > 0 && standardNameCache.TryGetValue(method.StandardID, out var sn2) ? sn2 : labTestName),
                                    decimalPrecision = pm?.DecimalPrecision ?? p.DecimalPrecision,
                                    conversionFactor = p.ConversionFactor,
                                    convertedValue = p.ConvertedValue,
                                    selectedUnit = p.SelectedUnit,
                                    inputType = inputType,
                                    dropdownOptions = dropdownOpts,
                                    expandedUncertainty = p.ExpandedUncertainty,
                                    coverageFactor = p.CoverageFactor,
                                    isWithinNablScope = p.IsWithinNablScope,
                                    nablScopeStatus = p.NablScopeStatus
                                });
                            }

                            var hybridGen = await LoadHybridCollectionsAsync(header.ID);

                            generalTests.Add(new
                            {
                                headerId = header.ID,
                                generalTestId = gt.ID,
                                testMethodId = method.ID,
                                laboratoryTestId = rootLabTestId,
                                // What the specification condition lookup matches on: spec lines hold the plan's own
                                // test node (sub-group) and the method specification id, not the root test or the plan row id
                                conditionLabTestId = labTestId,
                                conditionMethodId = (await ResolveMethodStandardAsync(null, method.StandardID)).tmsId ?? (method.StandardID > 0 ? method.StandardID : (long?)null),
                                subGroupId = (rootLabTestId != labTestId ? labTestId : gt.LaboratoryTestSubGroupID),
                                laboratoryTestSubGroupID = (rootLabTestId != labTestId ? labTestId : gt.LaboratoryTestSubGroupID),
                                leafNode = labTestName,
                                laboratoryTest = labTestName,
                                sequenceNo = header.SequenceNo,
                                totalSpecimens = totalSpecimens,
                                plannedQuantity = method.Quantity > 0 ? method.Quantity : 1,
                                quantity = method.Quantity > 0 ? method.Quantity : 1,
                                standard = method.StandardID,
                                standardName = method.StandardID > 0
                                    ? (standardNameCache.TryGetValue(method.StandardID, out var sn) ? sn
                                        : (standardNameCache[method.StandardID] = (await ResolveMethodStandardAsync(null, method.StandardID)).caption))
                                    : null,
                                reportNo = method.ReportNo,
                                specification1 = gt.Specification1,
                                specification2 = gt.Specification2,
                                specfication1Name = spec1Name,
                                specfication2Name = spec2Name,
                                testPlanID = plan.ID,
                                type = "General",
                                status = header.Status,
                                isOverallPass = header.IsOverallPass,
                                discipline = "Mechanical",
                                analysisTechnique = labTestName,
                                testPurpose = header.TestPurpose ?? "",
                                remarks = header.Remarks ?? "",
                                reportFormatId = resolvedReportFormatId,
                                reportFormatName = resolvedReportFormatName,
                                sampleType = truthfulSampleType,
                                sampling = samplingDescription,
                                specimenPreparation = prepDescription,
                                samplePreparationId = prepId,
                                sopFilePath = method.StandardID > 0 && methodSopMap.TryGetValue(method.StandardID, out var sop) ? sop : null,
                                isNabl = header.IsNabl,
                                roomTemperature = header.RoomTemperature,
                                roomHumidity = header.RoomHumidity,
                                labRoomId = header.LabRoomId,
                                // Layout & Retest (Hybrid Architecture)
                                layoutTemplateId = header.LayoutTemplateId,
                                layoutVersion = header.LayoutVersion,
                                layoutSnapshotJson = header.LayoutSnapshotJson,
                                executionExtraJson = header.ExecutionExtraJson,
                                pricingDimensionValue = header.PricingDimensionValue,
                                selectedPricingType = header.SelectedPricingType,
                                specDimensionalFactorID = header.SpecDimensionalFactorID,
                                specDimLowerSymbol = header.SpecDimLowerSymbol,
                                specDimLowerValue = header.SpecDimLowerValue,
                                specDimUpperSymbol = header.SpecDimUpperSymbol,
                                specDimUpperValue = header.SpecDimUpperValue,
                                specHeatTreatmentID = header.SpecHeatTreatmentID,
                                specProductConditionID1 = header.SpecProductConditionID1,
                                specProductConditionID2 = header.SpecProductConditionID2,
                                specProductSizeMasterID = header.SpecProductSizeMasterID,
                                specTestCondition = header.SpecTestCondition,
                                specSpecimenOrientationID = header.SpecSpecimenOrientationID,
                                retestOfHeaderId = header.RetestOfHeaderId,
                                retestReasonCode = header.RetestReasonCode,
                                readings = hybridGen.readings,
                                locations = hybridGen.locations,
                                traversePoints = hybridGen.traverse,
                                checklist = hybridGen.checklist,
                                observations = hybridGen.observations,
                                // Timing & Equipment
                                testStartTime = header.TestStartTime ?? header.StartedAt,
                                testEndTime = header.TestEndTime ?? header.CompletedAt,
                                performedByName = header.PerformedByName,
                                equipmentIdsJson = header.EquipmentIdsJson,
                                equipmentId = header.EquipmentID,

                                parameters = paramDtos,

                                images = header.Images.Select(img => new
                                {
                                    img.ID,
                                    img.FilePath,
                                    img.Caption,
                                }).ToList()
                            });
                        }
                    }
                }

                // ---- CHEMICAL TESTS ----
                var chemicalTests = new List<object>();
                foreach (var ct in plan.ChemicalTests)
                {
                    // ct.TestTypes or ct.Methods represents selected chemical analysis types / techniques
                    var typeLabIds = ct.TestTypes?.Where(tt => tt.IsSelected && (tt.LaboratoryTestAnalysisTypeID.HasValue || tt.LaboratoryTestID.HasValue))
                                                  .Select(tt => tt.LaboratoryTestAnalysisTypeID ?? tt.LaboratoryTestID!.Value)
                                                  .Distinct()
                                                  .ToList();

                    if ((typeLabIds == null || !typeLabIds.Any()) && ct.Methods?.Any() == true)
                    {
                        typeLabIds = ct.Methods.Where(m => !m.Cancel && m.LaboratoryTestAnalysisTypeID > 0)
                                               .Select(m => m.LaboratoryTestAnalysisTypeID)
                                               .Distinct()
                                               .ToList();
                    }

                    // If no explicit selected types found, fallback to ct.LaboratoryTestAnalysisTypeID
                    if (typeLabIds != null && typeLabIds.Any())
                    {
                        // create header for each labTestId
                        foreach (var labTestId in typeLabIds)
                        {
                            // typeLabIds may hold LaboratoryTestAnalysisType ids (chemical) — resolve
                            // to the parent LaboratoryTest id for the header FK.
                            var parentLabTestId = await ResolveChemicalParentLabTestIdAsync(labTestId);
                            if (parentLabTestId <= 0)
                                continue;

                            var header = await _db.TestResultHeaders
                                .Include(h => h.Parameters)
                                .Include(i => i.Images)
                                .FirstOrDefaultAsync(h =>
                                    h.SampleID == sampleId &&
                                    h.LaboratoryTestID == parentLabTestId &&
                                    h.TestPlanID == plan.ID);

                            if (header == null)
                            {
                                header = await AutoCreateChemicalHeaderAsync(sampleId, plan.ID, ct, parentLabTestId);
                            }
                            header.CertificateNo = inward?.CaseNo;
                            var ctStandardName = await GetChemMethodCaptionAsync(ct);

                            var chemParamDtos = new List<object>();
                            foreach (var p in header.Parameters.OrderBy(x => x.ID))
                            {
                                var pm = await GetOrFetchParamMaster(p.ParameterID);
                                var isCalc = p.IsCalculated || (pm != null && pm.IsCalculated) || !string.IsNullOrWhiteSpace(p.Formula) || !string.IsNullOrWhiteSpace(pm?.Formula);
                                var inputType = pm?.InputType ?? (p.ParameterType == "Qualitative" ? "Text" : "Decimal");
                                var dropdownOpts = pm?.DropdownOptions?.Where(o => o.IsActive).OrderBy(o => o.DisplayOrder).Select(o => new { displayText = o.DisplayText, value = o.Value, isDefault = o.IsDefault }).ToList() ?? new();
                                var formulaExpr = !string.IsNullOrWhiteSpace(p.Formula) ? p.Formula : pm?.Formula;
                                var formulaDisplay = !string.IsNullOrWhiteSpace(pm?.FormulaDisplay) ? pm.FormulaDisplay : null;

                                chemParamDtos.Add(new
                                {
                                    p.ID,
                                    p.ParameterID,
                                    p.ParameterName,
                                    unit = p.Unit,
                                    value = p.Value,
                                    minValue = p.MinValue,
                                    maxValue = p.MaxValue,
                                    specMinValue = p.SpecMinValue ?? p.MinValue,
                                    specMaxValue = p.SpecMaxValue ?? p.MaxValue,
                                    acceptanceCriteria = p.AcceptanceCriteria,
                                    p.Remarks,
                                    formulaExpression = formulaExpr,
                                    formulaDisplay = formulaDisplay,
                                    isCalculated = isCalc,
                                    p.SpecificationLineID,
                                    p.IsAdditional,
                                    isBillable = p.IsBillable,
                                    isReportable = p.IsReportable,
                                    reportableOverrideReason = p.ReportableOverrideReason,
                                    formulaVersion = p.FormulaVersion,
                                    specimenIndex = p.SpecimenIndex,
                                    isWithinLimit = p.IsWithinLimit,
                                    resultStatus = p.ResultStatus,
                                    parameterType = p.ParameterType ?? pm?.ParameterType ?? "",
                                    testMethodUsed = !string.IsNullOrWhiteSpace(p.TestMethodUsed) ? p.TestMethodUsed : (!string.IsNullOrWhiteSpace(ctStandardName) ? ctStandardName : "OES"),
                                    decimalPrecision = pm?.DecimalPrecision ?? p.DecimalPrecision,
                                    conversionFactor = p.ConversionFactor,
                                    convertedValue = p.ConvertedValue,
                                    selectedUnit = p.SelectedUnit,
                                    inputType = inputType,
                                    dropdownOptions = dropdownOpts,
                                    expandedUncertainty = p.ExpandedUncertainty,
                                    coverageFactor = p.CoverageFactor,
                                    isWithinNablScope = p.IsWithinNablScope,
                                    nablScopeStatus = p.NablScopeStatus
                                });
                            }

                            var hybridChem = await LoadHybridCollectionsAsync(header.ID);

                            chemicalTests.Add(new
                            {
                                headerId = header.ID,
                                chemicalTestId = ct.ID,
                                labTestId = labTestId,
                                parentLabTestId = parentLabTestId,
                                techniqueCodes = ct.TestTypes
                                    .Where(tt => tt.IsSelected && !tt.LaboratoryTestAnalysisTypeID.HasValue && !tt.LaboratoryTestID.HasValue && !string.IsNullOrWhiteSpace(tt.Name))
                                    .Select(tt => tt.Name!)
                                    .Distinct()
                                    .ToList(),
                                laboratoryTest = (await _db.LaboratoryTestAnalysisTypes.FindAsync(labTestId))?.Name 
                                              ?? (await _db.LaboratoryTests.FindAsync(labTestId))?.Name 
                                              ?? "Chemical Test",
                                sequenceNo = 1,
                                totalSpecimens = 1,
                                plannedQuantity = 1,
                                quantity = 1,
                                testMethodId = (long?)(ct.Methods?.FirstOrDefault(m => !m.Cancel)?.TestMethodSpecificationID ?? ct.Methods?.FirstOrDefault()?.TestMethodSpecificationID),
                                conditionLabTestId = labTestId,
                                conditionMethodId = (long?)(ct.Methods?.FirstOrDefault(m => !m.Cancel)?.TestMethodSpecificationID ?? ct.Methods?.FirstOrDefault()?.TestMethodSpecificationID),
                                standard = (long?)(ct.Methods?.FirstOrDefault(m => !m.Cancel)?.TestMethodSpecificationID ?? ct.Methods?.FirstOrDefault()?.TestMethodSpecificationID),
                                standardName = ctStandardName,
                                specification1 = ct.Specification1,
                                specification2 = ct.Specification2,
                                specfication1Name = ct.Specification1.HasValue ? await GetSpecificationNameWithGrade(ct.Specification1.Value) : string.Empty,
                                specfication2Name = ct.Specification2.HasValue ? await GetSpecificationNameWithGrade(ct.Specification2.Value) : string.Empty,
                                reportNo = ct.ReportNo,
                                testPlanID = plan.ID,
                                type = "Chemical",
                                status = header.Status,
                                isOverallPass = header.IsOverallPass,
                                discipline = "Chemical",
                                analysisTechnique = ct.TestTypes?.FirstOrDefault(tt => tt.IsSelected)?.Name ?? "OES (Optical Emission Spectroscopy)",
                                testPurpose = header.TestPurpose ?? "",
                                remarks = header.Remarks ?? "",
                                reportFormatId = resolvedReportFormatId,
                                reportFormatName = resolvedReportFormatName,
                                sampleType = truthfulSampleType,
                                sampling = samplingDescription,
                                specimenPreparation = prepDescription,
                                samplePreparationId = prepId,
                                sopFilePath = (ct.Methods?.FirstOrDefault(m => !m.Cancel)?.TestMethodSpecificationID ?? ct.Methods?.FirstOrDefault()?.TestMethodSpecificationID) is long chemMId && chemMId > 0 && methodSopMap.TryGetValue(chemMId, out var sopChem) ? sopChem : null,
                                isNabl = header.IsNabl,
                                roomTemperature = header.RoomTemperature,
                                roomHumidity = header.RoomHumidity,
                                labRoomId = header.LabRoomId,
                                // Layout & Retest (Hybrid Architecture)
                                layoutTemplateId = header.LayoutTemplateId,
                                layoutVersion = header.LayoutVersion,
                                layoutSnapshotJson = header.LayoutSnapshotJson,
                                executionExtraJson = header.ExecutionExtraJson,
                                pricingDimensionValue = header.PricingDimensionValue,
                                selectedPricingType = header.SelectedPricingType,
                                specDimensionalFactorID = header.SpecDimensionalFactorID,
                                specDimLowerSymbol = header.SpecDimLowerSymbol,
                                specDimLowerValue = header.SpecDimLowerValue,
                                specDimUpperSymbol = header.SpecDimUpperSymbol,
                                specDimUpperValue = header.SpecDimUpperValue,
                                specHeatTreatmentID = header.SpecHeatTreatmentID,
                                specProductConditionID1 = header.SpecProductConditionID1,
                                specProductConditionID2 = header.SpecProductConditionID2,
                                specProductSizeMasterID = header.SpecProductSizeMasterID,
                                specTestCondition = header.SpecTestCondition,
                                specSpecimenOrientationID = header.SpecSpecimenOrientationID,
                                retestOfHeaderId = header.RetestOfHeaderId,
                                retestReasonCode = header.RetestReasonCode,
                                readings = hybridChem.readings,
                                locations = hybridChem.locations,
                                traversePoints = hybridChem.traverse,
                                checklist = hybridChem.checklist,
                                observations = hybridChem.observations,
                                // Timing & Equipment
                                testStartTime = header.TestStartTime ?? header.StartedAt,
                                testEndTime = header.TestEndTime ?? header.CompletedAt,
                                performedByName = header.PerformedByName,
                                equipmentIdsJson = header.EquipmentIdsJson,
                                equipmentId = header.EquipmentID,
                                parameters = chemParamDtos,

                                images = header.Images.Select(img => new
                                {
                                    img.ID,
                                    img.FilePath,
                                    img.Caption,
                                }).ToList()
                            });
                        }
                    }
                }

                resultPlans.Add(new
                {
                    planId = plan.ID,
                    sampleNo = plan.SampleNo,
                    generalTests,
                    chemicalTests
                });
            }

            // top payload
            var payload = new
            {
                inward = new
                {
                    id = inward?.ID ?? 0,
                    caseNo = inward?.CaseNo,
                    customerID = inward?.CustomerID,
                    customerName = inward?.Customer?.Name,
                    customerAddress = inward?.Customer?.Address,
                    poNo = inward?.PurchaseOrder?.PONumber,
                    receivedOn = inward?.CollectionTime,
                    statementOfConformity = inward?.StatementOfConformity,
                    decisionRule = inward?.DecisionRule,
                    sampleReceiptNote = inward?.SampleReceiptNote
                },
                sample = new
                {
                    id = sample.ID,
                    sampleNo = sample.SampleNo,
                    sampleStatus = sample.SampleStatus,
                    details = sample.Details,
                    stampedAs = sample.Details,
                    natureOfSample = sample.ProductForm?.Name ?? sample.ProductMaster?.ProductName,
                    productMasterID = sample.ProductMasterID,
                    productMasterName = sample.ProductMaster?.ProductName,
                    productSizeMasterID = sample.ProductSizeMasterID,
                    productSizeDescription = sample.ProductSizeMaster?.DisplayName,
                    productSizeFormatted = !string.IsNullOrWhiteSpace(sample.ProductMaster?.ProductName) && !string.IsNullOrWhiteSpace(sample.ProductSizeMaster?.DisplayName)
                        ? $"{sample.ProductMaster.ProductName} ({sample.ProductSizeMaster.DisplayName})"
                        : !string.IsNullOrWhiteSpace(sample.ProductMaster?.ProductName)
                            ? sample.ProductMaster.ProductName
                            : !string.IsNullOrWhiteSpace(sample.ProductForm?.Name)
                                ? sample.ProductForm.Name
                                : "-",
                    metalClassificationID = sample.MetalClassificationID,
                    metalClassification = sample.MetalClassificationID.HasValue ? (await _db.MetalClassificationMasters.FindAsync(sample.MetalClassificationID.Value))?.Name : null,
                    productConditionID = sample.ProductConditionID,
                    productCondition = sample.ProductCondition?.Name,
                    specimenOrientation = sample.SpecimenOrientation?.Name,
                    productForm = sample.ProductForm?.Name,
                    heatTreatment = sample.ProductCondition?.LinkedHeatTreatment?.Name,
                    // grade picked on the result screen (assign-grade); the screen reloads limits from it
                    assignedGradeID = sample.AssignedGradeID,
                    specificationGradeName = sample.AssignedGradeID.HasValue
                        ? await _db.SpecificationGrades.AsNoTracking().Where(g => g.ID == sample.AssignedGradeID.Value).Select(g => g.Grade).FirstOrDefaultAsync()
                        : null,
                    remarks = sample.Remarks,
                    quantity = sample.Quantity,
                    thickness = sample.Thickness,
                    diameter = sample.Diameter,
                    width = sample.Width,
                    length = sample.Length,
                    crossSectionArea = sample.Diameter.HasValue && sample.Diameter > 0
                        ? Math.Round((decimal)(Math.PI / 4) * sample.Diameter.Value * sample.Diameter.Value, 4)
                        : sample.Thickness.HasValue && sample.Width.HasValue && sample.Thickness > 0 && sample.Width > 0
                            ? Math.Round(sample.Thickness.Value * sample.Width.Value, 4)
                            : (decimal?)null,
                    gaugeLength = sample.Diameter.HasValue && sample.Diameter > 0
                        ? Math.Round(5.65m * (decimal)Math.Sqrt((double)((decimal)(Math.PI / 4) * sample.Diameter.Value * sample.Diameter.Value)), 2)
                        : sample.Thickness.HasValue && sample.Width.HasValue && sample.Thickness > 0 && sample.Width > 0
                            ? Math.Round(5.65m * (decimal)Math.Sqrt((double)(sample.Thickness.Value * sample.Width.Value)), 2)
                            : (decimal?)null,
                    additionalDetails = sample.AdditionalDetails.Select(ad => new { ad.Label, ad.Value }),
                    sampleType = truthfulSampleType,
                    sampling = samplingDescription,
                    specimenPreparation = prepDescription,
                    samplePreparationId = prepId,
                    reportFormatId = resolvedReportFormatId,
                    reportFormatName = resolvedReportFormatName
                },
                plans = resultPlans
            };

            return payload;
        }

        /// <summary>
        /// Auto-create header for general (mechanical) test.
        /// Parameters are added from specification lines when available via AutoCreateHeadersFromPlanAsync.
        /// This method creates a header without pre-populated parameters (they can be added manually).
        /// </summary>
        private async Task<TestResultHeader> AutoCreateHeaderForLabTestAsync(long sampleId, long planId, long labTestId)
        {
            var rootLabTestId = await ResolveRootFromGeneralMethodAsync(labTestId);

            // Double-check: return existing header if another thread/request already created it
            var existing = await _db.TestResultHeaders
                .Include(h => h.Parameters)
                .FirstOrDefaultAsync(h =>
                    h.SampleID == sampleId &&
                    h.TestPlanID == planId &&
                    (h.LaboratoryTestID == rootLabTestId || h.LaboratoryTestID == labTestId) &&
                    (h.TestID == null || h.TestID == labTestId));

            if (existing != null)
                return existing;

            var header = new TestResultHeader
            {
                SampleID = sampleId,
                LaboratoryTestID = rootLabTestId,
                TestID = labTestId,
                TestPlanID = planId,
                SequenceNo = 1,
                CreatedBy = loggedInUser.EmployeeID,
                CreatedOn = DateTime.UtcNow,
                Status = "Pending"
            };

            _db.TestResultHeaders.Add(header);
            await _db.SaveChangesAsync();

            return header;
        }

        /// <summary>
        /// Root LaboratoryTest.ID for a general (mechanical) plan method.
        /// GeneralTestMethod.LaboratoryTestID holds a LaboratoryTestSubGroup id: the plan's general-test dropdown
        /// (LaboratoryTestRepository.GetGeneralTestMethodDropdown) lists sub-groups only. Sub-group and LaboratoryTests ids
        /// overlap (sub-group 16 "Machined Round Bar" belongs to Tensile 1, while LaboratoryTests 16 is another test), so the
        /// sub-group table is read first. The id is taken as a LaboratoryTests id only when no sub-group has it
        /// (dropdown fallback when a lab has no sub-groups yet).
        /// Storing a sub-group id in TestResultHeaders.LaboratoryTestID breaks pricing and the header FK.
        /// </summary>
        private async Task<long> ResolveRootFromGeneralMethodAsync(long methodTestId)
        {
            if (methodTestId <= 0) return methodTestId;

            var subGroupRoot = await _db.LaboratoryTestSubGroups
                .Where(sg => sg.ID == methodTestId)
                .Select(sg => (long?)sg.LaboratoryTestID)
                .FirstOrDefaultAsync();
            if (subGroupRoot.HasValue && subGroupRoot.Value > 0)
                return subGroupRoot.Value;

            return methodTestId;
        }

        /// <summary>
        /// Root LaboratoryTest.ID and TestID for a header created during Save (no header id yet).
        /// General: TestResultGroupDto.TestMethodId is the GeneralTestMethod.ID, so the plan row is read and its
        /// sub-group id resolved. Without a plan row, LaboratoryTestId is the root id the result-entry payload sent.
        /// Chemical: LaboratoryTestId is an analysis-type id or a LaboratoryTests id.
        /// </summary>
        private async Task<(long rootLabTestId, long? testId)> ResolveSaveGroupTestIdsAsync(TestResultGroupDto g, bool isChemical)
        {
            if (isChemical)
                return (await ResolveChemicalParentLabTestIdAsync(g.LaboratoryTestId), g.LaboratoryTestId);

            if (g.TestMethodId > 0)
            {
                var methodTestId = await _db.GeneralTestMethods
                    .Where(m => m.ID == g.TestMethodId)
                    .Select(m => (long?)m.LaboratoryTestID)
                    .FirstOrDefaultAsync();
                if (methodTestId.HasValue && methodTestId.Value > 0)
                    return (await ResolveRootFromGeneralMethodAsync(methodTestId.Value), methodTestId.Value);
            }

            // The result-entry payload sends laboratoryTestId = the root LaboratoryTests id for general tests.
            return (g.LaboratoryTestId, g.LaboratoryTestId);
        }

        /// <summary>
        /// Root LaboratoryTest.ID for a chemical plan id: an analysis-type id (ChemicalTestType.LaboratoryTestAnalysisTypeID,
        /// ChemicalTestMethod.LaboratoryTestAnalysisTypeID) or a LaboratoryTests id (ChemicalTestType.LaboratoryTestID).
        /// </summary>
        private async Task<long> ResolveChemicalParentLabTestIdAsync(long id)
        {
            if (id <= 0) return id;

            var at = await _db.LaboratoryTestAnalysisTypes
                .Include(a => a.SubGroup)
                .FirstOrDefaultAsync(a => a.ID == id);
            if (at?.SubGroup != null && at.SubGroup.LaboratoryTestID > 0)
                return at.SubGroup.LaboratoryTestID;

            if (await _db.LaboratoryTests.AnyAsync(t => t.ID == id))
                return id;

            var subGroupRoot = await _db.LaboratoryTestSubGroups
                .Where(sg => sg.ID == id)
                .Select(sg => (long?)sg.LaboratoryTestID)
                .FirstOrDefaultAsync();
            return subGroupRoot.HasValue && subGroupRoot.Value > 0 ? subGroupRoot.Value : id;
        }

        /// <summary>
        /// Auto-create header for chemical test: create parameters from ChemicalTest.Elements
        /// and set MinValue/MaxValue from element data. header is linked to a specific laboratory test (labTestId)
        /// </summary>
        private async Task<TestResultHeader> AutoCreateChemicalHeaderAsync(long sampleId, long planId, ChemicalTest ct, long labTestId)
        {
            // Double-check: return existing header if another thread/request already created it
            var existing = await _db.TestResultHeaders
                .Include(h => h.Parameters)
                .FirstOrDefaultAsync(h =>
                    h.SampleID == sampleId &&
                    h.LaboratoryTestID == labTestId &&
                    h.TestPlanID == planId);

            if (existing != null)
                return existing;

            var header = new TestResultHeader
            {
                SampleID = sampleId,
                LaboratoryTestID = labTestId,
                TestPlanID = planId,
                CreatedBy = 0,
                CreatedOn = DateTime.UtcNow,
                Status = "Pending"
            };

            // Elements are specification lines with ParameterID and Min/Max values
            foreach (var el in ct.Elements)
            {
                // Try to load parameter master to get name/unit (if exists)
                ParameterMaster? pm = null;
                if (el.ParameterID > 0)
                    pm = await _db.ParameterMasters
                        .Include(p => p.ParameterUnit)
                        .FirstOrDefaultAsync(p => p.ID == el.ParameterID);

                header.Parameters.Add(new TestResultParameter
                {
                    ParameterID = el.ParameterID,
                    ParameterName = pm?.Name ?? el.ParameterUnit ?? string.Empty,
                    Unit = (await ResolveElementUnitAsync(el, pm)) ?? string.Empty,
                    Value = null,
                    Formula = null,
                    IsCalculated = false,
                    IsAdditional = false,
                    MinValue = el.MinValue,
                    MaxValue = el.MaxValue,
                    SpecMinValue = el.MinValue,
                    SpecMaxValue = el.MaxValue,
                    SpecificationLineID = el.SpecificationLineID
                });
            }

            _db.TestResultHeaders.Add(header);
            await _db.SaveChangesAsync();

            return header;
        }

        /// <summary>
        /// Resolve display unit for a chemical element row.
        /// Priority: explicit element unit text → unit master by ParameterUnitID
        /// (base or equivalent) → parameter master unit → empty.
        /// </summary>
        private async Task<string?> ResolveElementUnitAsync(ChemicalTestElement el, ParameterMaster? pm)
        {
            if (!string.IsNullOrWhiteSpace(el.ParameterUnit))
                return el.ParameterUnit;
            if (el.ParameterUnitID > 0)
            {
                var baseUnit = await _db.ParameterUnitMasters
                    .FirstOrDefaultAsync(u => u.ID == el.ParameterUnitID);
                if (!string.IsNullOrWhiteSpace(baseUnit?.Name))
                    return baseUnit.Name;
                var equiv = await _db.ParameterUnitEquivalents
                    .FirstOrDefaultAsync(e => e.ID == el.ParameterUnitID);
                if (!string.IsNullOrWhiteSpace(equiv?.Name))
                    return equiv.Name;
            }
            return pm?.ParameterUnit?.Name;
        }

        /// <summary>
        /// Caption for a chemical test's first active method (TMS id based).
        /// </summary>
        private async Task<string> GetChemMethodCaptionAsync(ChemicalTest ct)
        {
            var m = ct.Methods?.FirstOrDefault(x => !x.Cancel) ?? ct.Methods?.FirstOrDefault();
            if (m?.TestMethodSpecificationID == null || m.TestMethodSpecificationID <= 0)
                return string.Empty;
            var (_, _, caption) = await ResolveMethodStandardAsync(m.TestMethodSpecificationID, m.TestMethodSpecificationID);
            return caption;
        }

        /// <summary>
        /// "IS 1608 - (Part 1) : 2022". Nothing is repeated: the organisation when the standard already starts with it,
        /// the part when the standard already names it, the year when the version is that year.
        /// </summary>
        internal static string BuildMethodCaption(string? org, string? standard, string? part, string? version, string? year)
        {
            var std = (standard ?? "").Trim();
            var o = (org ?? "").Trim();
            var name = o.Length > 0 && !std.StartsWith(o, StringComparison.OrdinalIgnoreCase) ? $"{o} {std}" : std;
            var p = (part ?? "").Trim();
            if (p.Length > 0 && name.IndexOf(p, StringComparison.OrdinalIgnoreCase) < 0) name += $" - ({p})";
            var v = (version ?? "").Trim();
            var y = (year ?? "").Trim();
            var tail = y.Length > 0 && v.IndexOf(y, StringComparison.OrdinalIgnoreCase) < 0 ? $"{v} {y}".Trim() : v;
            return (tail.Length > 0 ? $"{name} : {tail}" : name).Trim();
        }

        /// <summary>
        /// Resolve a stored method standard reference to (versionId, tmsId, caption).
        /// Plans store a VERSION id in StandardID for general methods and a TMS id for
        /// chemical methods — try version first, then TMS.
        /// </summary>
        private async Task<(long? versionId, long? tmsId, string caption)> ResolveMethodStandardAsync(long? tmsId, long? versionOrTmsId)
        {
            TestMethodSpecificationVersion? ver = null;
            if (versionOrTmsId.HasValue && versionOrTmsId.Value > 0)
                ver = await _db.TestMethodSpecificationVersions
                    .Include(v => v.TestMethodSpecification)
                    .FirstOrDefaultAsync(v => v.ID == versionOrTmsId.Value);
            TestMethodSpecification? spec = ver?.TestMethodSpecification;
            if (spec == null && tmsId.HasValue && tmsId.Value > 0)
                spec = await _db.TestMethodSpecifications.FirstOrDefaultAsync(s => s.ID == tmsId.Value);
            if (spec == null && versionOrTmsId.HasValue && versionOrTmsId.Value > 0)
                spec = await _db.TestMethodSpecifications.FirstOrDefaultAsync(s => s.ID == versionOrTmsId.Value);
            if (spec == null) return (ver?.ID, null, string.Empty);
            var orgName = (await _db.StandardOrganizationMasters.FirstOrDefaultAsync(o => o.ID == spec.StandardOrganizationID))?.Name ?? string.Empty;
            string caption;
            if (ver != null)
            {
                caption = BuildMethodCaption(orgName, spec.TestMethodStandard, spec.Part, ver.Version, ver.Year);
            }
            else
                caption = spec.DisplayTitle ?? $"{orgName} {spec.TestMethodStandard}".Trim();
            return (ver?.ID, spec.ID, caption.Trim());
        }

        /// <summary>
        /// Reselect test method / specification from result entry.
        /// Updates the underlying plan rows (general method StandardID / chemical method
        /// TestMethodSpecificationID + Specification1) and syncs the sample grade.
        /// Blocked once the test is verified / pending verification.
        /// </summary>
        public async Task<UpdateResultPlanMethodResult> UpdateResultPlanMethodAsync(UpdateResultPlanMethodDto dto)
        {
            var header = await _db.TestResultHeaders.FirstOrDefaultAsync(h => h.ID == dto.HeaderId)
                ?? throw new KeyNotFoundException($"Test header {dto.HeaderId} not found.");
            if (header.Status != "Pending" && header.Status != "VerificationRejected")
                throw new InvalidOperationException($"Cannot change method or specification — test configuration is locked in '{header.Status}' status.");

            var plan = await _db.TestPlans
                .Include(p => p.GeneralTests).ThenInclude(g => g.Methods)
                .Include(p => p.ChemicalTests).ThenInclude(c => c.Methods)
                .FirstOrDefaultAsync(p => p.ID == header.TestPlanID)
                ?? throw new KeyNotFoundException($"Test plan {header.TestPlanID} not found.");

            var result = new UpdateResultPlanMethodResult { HeaderId = header.ID };

            // Resolve method ids (accept version id in either field)
            long? tmsId = dto.TestMethodSpecificationID;
            long? verId = dto.TestMethodSpecificationVersionID;
            if (verId.HasValue && verId.Value > 0)
            {
                var ver = await _db.TestMethodSpecificationVersions.FirstOrDefaultAsync(v => v.ID == verId.Value)
                    ?? throw new KeyNotFoundException($"Method version {verId} not found.");
                tmsId = ver.TestMethodSpecificationID;
            }
            else if (tmsId.HasValue && tmsId.Value > 0)
            {
                var verById = await _db.TestMethodSpecificationVersions
                    .FirstOrDefaultAsync(v => v.ID == tmsId.Value);
                if (verById != null)
                {
                    verId = verById.ID;
                    tmsId = verById.TestMethodSpecificationID;
                }
                else
                {
                    var spec = await _db.TestMethodSpecifications.FirstOrDefaultAsync(s => s.ID == tmsId.Value)
                        ?? throw new KeyNotFoundException($"Test method {tmsId} not found.");
                    verId = (await _db.TestMethodSpecificationVersions
                        .Where(v => v.TestMethodSpecificationID == spec.ID)
                        .OrderByDescending(v => v.IsDefault)
                        .ThenByDescending(v => v.ID)
                        .FirstOrDefaultAsync())?.ID;
                }
            }

            // Validate + apply specification (grade) change
            long? gradeId = dto.Specification1;
            if (gradeId.HasValue && gradeId.Value > 0)
            {
                var gradeOk = await _db.SpecificationGrades.AnyAsync(g => g.ID == gradeId.Value);
                if (!gradeOk)
                    throw new KeyNotFoundException($"Specification grade {gradeId} not found.");
            }

            var gen = plan.GeneralTests.FirstOrDefault(g => g.Methods.Any(m => !m.Cancel && m.LaboratoryTestID == header.LaboratoryTestID))
                ?? plan.GeneralTests.FirstOrDefault();
            var chem = plan.ChemicalTests.FirstOrDefault();

            if (gen != null && (gen.Methods.Any(m => !m.Cancel && m.LaboratoryTestID == header.LaboratoryTestID) || chem == null))
            {
                var targets = gen.Methods.Where(m => !m.Cancel && m.LaboratoryTestID == header.LaboratoryTestID).ToList();
                if (!targets.Any()) targets = gen.Methods.Where(m => !m.Cancel).ToList();
                if (verId.HasValue && verId.Value > 0)
                    foreach (var m in targets) m.StandardID = verId.Value;
                if (gradeId.HasValue)
                    gen.Specification1 = gradeId.Value;
                result.TestMethodSpecificationVersionID = targets.FirstOrDefault()?.StandardID;
            }
            else if (chem != null)
            {
                if (tmsId.HasValue && tmsId.Value > 0)
                    foreach (var m in chem.Methods.Where(m => !m.Cancel))
                        m.TestMethodSpecificationID = tmsId.Value;
                if (gradeId.HasValue)
                    chem.Specification1 = gradeId.Value;
                result.TestMethodSpecificationID = tmsId;
                result.TestMethodSpecificationVersionID = verId;
            }

            if (gradeId.HasValue && gradeId.Value > 0)
            {
                var sample = await _db.SampleDetails.FirstOrDefaultAsync(s => s.ID == header.SampleID);
                if (sample != null)
                    sample.SpecificationGradeID = gradeId.Value;
                result.Specification1 = gradeId.Value;
                result.SpecName = await GetSpecificationNameWithGrade(gradeId.Value);
            }

            await _db.SaveChangesAsync();

            if (tmsId.HasValue && tmsId.Value > 0)
            {
                var (_, resolvedTms, caption) = await ResolveMethodStandardAsync(tmsId, verId ?? result.TestMethodSpecificationVersionID);
                result.TestMethodSpecificationID = resolvedTms ?? tmsId;
                result.TestMethodSpecificationVersionID = verId ?? result.TestMethodSpecificationVersionID;
                result.MethodName = caption;
            }

            return result;
        }

        /// <summary>
        /// Auto-create TestResultHeaders from an approved plan (ISO 17025 compliant).
        /// Mechanical: parameters from SpecificationLine (Type="mechanical") linked to lab test.
        /// Chemical: parameters from ChemicalTestElement (already specification-driven).
        /// Load parameters from specification into an existing TestResultHeader.
        /// Reuses BuildMechanicalParametersAsync to get spec lines, skips duplicates.
        /// </summary>
        public async Task<object> LoadParametersFromSpecAsync(long headerId)
        {
            var header = await _db.TestResultHeaders
                .Include(h => h.Parameters)
                .FirstOrDefaultAsync(h => h.ID == headerId)
                ?? throw new KeyNotFoundException("Test header not found.");

            if (header.Status != "Pending" && header.Status != "VerificationRejected")
                throw new InvalidOperationException($"Cannot reload parameters — test configuration is locked in '{header.Status}' status.");

            var plan = await _db.TestPlans
                .Include(p => p.GeneralTests)
                .Include(p => p.ChemicalTests)
                    .ThenInclude(ct => ct.TestTypes)
                .Include(p => p.ChemicalTests)
                    .ThenInclude(ct => ct.Elements)
                        .ThenInclude(e => e.Parameter)
                .FirstOrDefaultAsync(p => p.ID == header.TestPlanID);

            var warnings = new List<string>();
            var specParams = new List<TestResultParameter>();

            // Detect: is this header for a General test or Chemical test?
            // Check if header's LaboratoryTestID exists in any ChemicalTestType
            bool isChemical = false;
            if (plan != null)
            {
                // Direct DB query — more reliable than navigational Include
                isChemical = await _db.Set<ChemicalTestType>()
                    .AnyAsync(tt => tt.IsSelected
                        && tt.LaboratoryTestID == header.LaboratoryTestID
                        && plan.ChemicalTests.Select(ct => ct.ID).Contains(tt.ChemicalTestID));
            }

            if (!isChemical && plan != null)
            {
                // ── GENERAL/MECHANICAL: load from SpecificationLine (Type="mechanical") ──
                var specIds = new List<long>();
                foreach (var gt in plan.GeneralTests)
                {
                    if (gt.Specification1.HasValue && gt.Specification1.Value > 0) specIds.Add(gt.Specification1.Value);
                    if (gt.Specification2.HasValue && gt.Specification2.Value > 0) specIds.Add(gt.Specification2.Value);
                }
                specParams = await BuildMechanicalParametersAsync(header.LaboratoryTestID, specIds, warnings);
            }
            else if (isChemical && plan != null)
            {
                // ── CHEMICAL: load from ChemicalTestElement (elements like Fe, Cu, Ni) ──
                var chemTest = plan.ChemicalTests.FirstOrDefault(ct =>
                    ct.TestTypes != null && ct.TestTypes.Any(tt => tt.LaboratoryTestID == header.LaboratoryTestID));

                if (chemTest != null)
                {
                    // Also load from chemical spec lines (Type="chemical")
                    var chemSpecIds = new List<long>();
                    if (chemTest.Specification1.HasValue && chemTest.Specification1.Value > 0) chemSpecIds.Add(chemTest.Specification1.Value);
                    if (chemTest.Specification2.HasValue && chemTest.Specification2.Value > 0) chemSpecIds.Add(chemTest.Specification2.Value);

                    // First: elements from ChemicalTestElement
                    foreach (var el in chemTest.Elements.Where(e => e.ParameterID > 0))
                    {
                        var pm = el.Parameter ?? await _db.ParameterMasters
                            .Include(p => p.ParameterUnit)
                            .FirstOrDefaultAsync(p => p.ID == el.ParameterID);

                        if (pm == null) continue;

                        specParams.Add(new TestResultParameter
                        {
                            ParameterID = pm.ID,
                            ParameterName = pm.Name,
                            Unit = pm.ParameterUnit?.Name ?? el.ParameterUnit ?? "%",
                            Value = null,
                            IsCalculated = false,
                            IsAdditional = false,
                            MinValue = el.MinValue,
                            MaxValue = el.MaxValue,
                            SpecMinValue = el.MinValue,
                            SpecMaxValue = el.MaxValue,
                            SpecificationLineID = el.SpecificationLineID,
                            ParameterType = "Quantitative"
                        });
                    }

                    // Second: spec lines (Type="chemical") if any additional
                    if (chemSpecIds.Any())
                    {
                        var chemSpecLines = await _db.SpecificationLines
                            .Include(sl => sl.Parameter)
                                .ThenInclude(p => p.ParameterUnit)
                            .Where(sl => sl.SpecificationGradeID.HasValue
                                && chemSpecIds.Contains(sl.SpecificationGradeID.Value)
                                && sl.Type == "chemical"
                                && sl.ParameterID.HasValue)
                            .ToListAsync();

                        var alreadyAdded = specParams.Select(p => p.ParameterID).ToHashSet();
                        foreach (var sl in chemSpecLines.Where(s => s.ParameterID.HasValue && !alreadyAdded.Contains(s.ParameterID.Value)))
                        {
                            var pm = sl.Parameter;
                            if (pm == null) continue;

                            var formulaExpr = !string.IsNullOrWhiteSpace(sl.Equation) ? sl.Equation.Trim() : pm.Formula;
                            var isCalc = !string.IsNullOrWhiteSpace(sl.Equation) || pm.IsCalculated;

                            specParams.Add(new TestResultParameter
                            {
                                ParameterID = pm.ID,
                                ParameterName = pm.Name,
                                Unit = pm.ParameterUnit?.Name ?? sl.ParameterUnit?.Name ?? string.Empty,
                                Value = null,
                                IsCalculated = isCalc,
                                Formula = formulaExpr,
                                FormulaExpression = formulaExpr,
                                IsAdditional = false,
                                MinValue = sl.MinValue,
                                MaxValue = sl.MaxValue,
                                SpecMinValue = sl.MinValue,
                                SpecMaxValue = sl.MaxValue,
                                SpecificationLineID = sl.ID,
                                ParameterType = "Quantitative"
                            });
                        }
                    }
                }
                else
                {
                    warnings.Add("Chemical test definition not found in test plan.");
                }
            }

            // Skip parameters already present
            var existingParamIds = header.Parameters.Select(p => p.ParameterID).ToHashSet();
            int added = 0;
            foreach (var p in specParams)
            {
                if (existingParamIds.Contains(p.ParameterID)) continue;
                existingParamIds.Add(p.ParameterID);
                header.Parameters.Add(new TestResultParameter
                {
                    ParameterID = p.ParameterID,
                    ParameterName = p.ParameterName,
                    Unit = p.Unit ?? string.Empty,
                    Value = null,
                    Formula = p.Formula,
                    IsCalculated = p.IsCalculated,
                    IsAdditional = false,
                    MinValue = p.MinValue,
                    MaxValue = p.MaxValue,
                    SpecMinValue = p.SpecMinValue,
                    SpecMaxValue = p.SpecMaxValue,
                    AcceptanceCriteria = p.AcceptanceCriteria,
                    SpecificationLineID = p.SpecificationLineID,
                    ParameterType = p.ParameterType,
                    IsBillable = true
                });
                added++;
            }

            await _db.SaveChangesAsync();
            return new { added, warnings };
        }

        /// <summary>
        /// Each unit of Quantity = 1 independent TestResultHeader.
        /// </summary>
        public async Task<AutoCreateHeadersResponse> AutoCreateHeadersFromPlanAsync(long planId)
        {
            var response = new AutoCreateHeadersResponse();

            var plan = await _db.TestPlans
                .Include(p => p.GeneralTests)
                    .ThenInclude(gt => gt.Methods)
                .Include(p => p.ChemicalTests)
                    .ThenInclude(ct => ct.Elements)
                .FirstOrDefaultAsync(p => p.ID == planId);

            if (plan == null)
            {
                response.Success = false;
                response.Warnings.Add($"Plan {planId} not found.");
                return response;
            }

            var sampleId = plan.SampleID;

            // ── General (Mechanical) Tests ──
            foreach (var generalTest in plan.GeneralTests)
            {
                // Collect specification IDs for this general test
                var specIds = new List<long>();
                if (generalTest.Specification1.HasValue && generalTest.Specification1.Value > 0) specIds.Add(generalTest.Specification1.Value);
                if (generalTest.Specification2.HasValue && generalTest.Specification2.Value > 0)
                    specIds.Add(generalTest.Specification2.Value);

                foreach (var method in generalTest.Methods)
                {
                    if (method.LaboratoryTestID <= 0) continue;

                    var quantity = method.Quantity > 0 ? method.Quantity : 1;
                    var rootLabTestId = await ResolveRootFromGeneralMethodAsync(method.LaboratoryTestID);

                    var methodTestId = method.LaboratoryTestID;
                    var existingHeader = await _db.TestResultHeaders
                        .Include(h => h.Parameters)
                        .FirstOrDefaultAsync(h =>
                            h.SampleID == sampleId &&
                            h.TestPlanID == planId &&
                            (h.LaboratoryTestID == rootLabTestId || h.LaboratoryTestID == methodTestId) &&
                            (h.TestID == null || h.TestID == methodTestId));

                    if (existingHeader == null)
                    {
                        // 1 Planned Test Row = 1 TestResultHeader
                        var baseSeq = await _db.TestResultHeaders
                            .Where(h => h.SampleID == sampleId && h.LaboratoryTestID == rootLabTestId && h.TestPlanID == planId)
                            .Select(h => (int?)h.SequenceNo)
                            .MaxAsync() ?? 0;

                        // Build parameters using ISO 17025 hybrid approach
                        var parameters = await BuildMechanicalParametersAsync(method.LaboratoryTestID, specIds, response.Warnings);

                        var header = new TestResultHeader
                        {
                            SampleID = sampleId,
                            LaboratoryTestID = rootLabTestId,
                            TestID = method.LaboratoryTestID,
                            TestPlanID = planId,
                            SequenceNo = baseSeq + 1,
                            CreatedBy = loggedInUser.EmployeeID,
                            CreatedOn = DateTime.UtcNow,
                            Status = "Pending"
                        };

                        // Clone parameters for each specimen index 0..quantity-1
                        for (int s = 0; s < quantity; s++)
                        {
                            foreach (var p in parameters)
                            {
                                header.Parameters.Add(new TestResultParameter
                                {
                                    ParameterID = p.ParameterID,
                                    ParameterName = p.ParameterName,
                                    Unit = p.Unit ?? string.Empty,
                                    Value = null,
                                    Formula = p.Formula,
                                    FormulaExpression = p.Formula,
                                    IsCalculated = p.IsCalculated,
                                    IsAdditional = false,
                                    MinValue = p.MinValue,
                                    MaxValue = p.MaxValue,
                                    SpecMinValue = p.SpecMinValue,
                                    SpecMaxValue = p.SpecMaxValue,
                                    AcceptanceCriteria = p.AcceptanceCriteria,
                                    SpecificationLineID = p.SpecificationLineID,
                                    ParameterType = p.ParameterType,
                                    DecimalPrecision = p.DecimalPrecision,
                                    IsReportable = p.IsReportable,
                                    SpecimenIndex = s
                                });
                            }
                        }

                        _db.TestResultHeaders.Add(header);
                        response.HeadersCreated++;
                    }
                    else
                    {
                        // Header already exists; ensure specimen parameter rows exist up to planned quantity
                        var currentMaxSpec = existingHeader.Parameters.Any()
                            ? (existingHeader.Parameters.Max(p => p.SpecimenIndex ?? 0) + 1)
                            : 0;

                        if (quantity > currentMaxSpec)
                        {
                            var parameters = await BuildMechanicalParametersAsync(method.LaboratoryTestID, specIds, response.Warnings);
                            for (int s = currentMaxSpec; s < quantity; s++)
                            {
                                foreach (var p in parameters)
                                {
                                    existingHeader.Parameters.Add(new TestResultParameter
                                    {
                                        ParameterID = p.ParameterID,
                                        ParameterName = p.ParameterName,
                                        Unit = p.Unit ?? string.Empty,
                                        Value = null,
                                        Formula = p.Formula,
                                        FormulaExpression = p.Formula,
                                        IsCalculated = p.IsCalculated,
                                        IsAdditional = false,
                                        MinValue = p.MinValue,
                                        MaxValue = p.MaxValue,
                                        SpecMinValue = p.SpecMinValue,
                                        SpecMaxValue = p.SpecMaxValue,
                                        AcceptanceCriteria = p.AcceptanceCriteria,
                                        SpecificationLineID = p.SpecificationLineID,
                                        ParameterType = p.ParameterType,
                                        DecimalPrecision = p.DecimalPrecision,
                                        IsReportable = p.IsReportable,
                                        SpecimenIndex = s
                                    });
                                }
                            }
                        }
                    }
                }
            }

            // ── Chemical Tests ──
            foreach (var chemTest in plan.ChemicalTests)
            {
                // Chemical tests use ChemicalTestType for lab test IDs
                var labTestIds = await _db.Set<ChemicalTestType>()
                    .Where(tt => tt.ChemicalTestID == chemTest.ID && tt.IsSelected)
                    .Select(tt => tt.LaboratoryTestID ?? 0)
                    .Where(id => id > 0)
                    .ToListAsync();

                // Legacy fallback: rows saved before parent resolution carry only the
                // analysis-type id — resolve those to parent LaboratoryTest ids.
                if (!labTestIds.Any())
                {
                    var legacyTypeIds = await _db.Set<ChemicalTestType>()
                        .Where(tt => tt.ChemicalTestID == chemTest.ID && tt.IsSelected
                            && tt.LaboratoryTestAnalysisTypeID.HasValue && tt.LaboratoryTestAnalysisTypeID.Value > 0)
                        .Select(tt => tt.LaboratoryTestAnalysisTypeID!.Value)
                        .Distinct()
                        .ToListAsync();
                    foreach (var aid in legacyTypeIds)
                    {
                        var parent = await ResolveChemicalParentLabTestIdAsync(aid);
                        if (parent > 0 && !labTestIds.Contains(parent))
                            labTestIds.Add(parent);
                    }
                }

                foreach (var labTestId in labTestIds)
                {
                    var exists = await _db.TestResultHeaders.AnyAsync(h =>
                        h.SampleID == sampleId &&
                        h.LaboratoryTestID == labTestId &&
                        h.TestPlanID == planId);

                    if (exists) continue;

                    await AutoCreateChemicalHeaderAsync(sampleId, planId, chemTest, labTestId);
                    response.HeadersCreated++;
                }
            }

            // Check specimen quantity (Gap 6 warning)
            await AddQuantityWarnings(plan, sampleId, response.Warnings);

            await _db.SaveChangesAsync();
            return response;
        }

        /// <summary>
        /// Build mechanical test parameters from specification lines linked to this lab test.
        /// Parameters come from SpecificationLine (Type="mechanical") with min/max acceptance criteria.
        /// </summary>
        private async Task<List<TestResultParameter>> BuildMechanicalParametersAsync(
            long labTestId, List<long> specIds, List<string> warnings)
        {
            var result = new List<TestResultParameter>();

            var subGroup = labTestId > 0 ? await _db.LaboratoryTestSubGroups.FirstOrDefaultAsync(sg => sg.ID == labTestId) : null;
            var labTest = labTestId > 0 ? await _db.LaboratoryTests.FirstOrDefaultAsync(t => t.ID == labTestId) : null;

            var labTestName = subGroup?.ReportTestName ?? subGroup?.Name ?? labTest?.Name ?? $"LabTest#{labTestId}";

            // 1. Target test identifiers
            var targetSubGroupIds = new HashSet<long>();
            var targetLabTestIds = new HashSet<long>();

            if (subGroup != null)
            {
                targetSubGroupIds.Add(subGroup.ID);
                targetLabTestIds.Add(subGroup.LaboratoryTestID);
            }
            if (labTest != null)
            {
                targetLabTestIds.Add(labTest.ID);
                var childSubGroupIds = await _db.LaboratoryTestSubGroups
                    .Where(sg => sg.LaboratoryTestID == labTest.ID)
                    .Select(sg => sg.ID)
                    .ToListAsync();
                foreach (var id in childSubGroupIds) targetSubGroupIds.Add(id);
            }
            if (labTestId > 0)
            {
                targetLabTestIds.Add(labTestId);
                targetSubGroupIds.Add(labTestId);
            }

            // 2. PRIMARY SOURCE OF TRUTH: Load parameters configured on the selected Laboratory Test / SubGroup
            var labTestSubGroupParams = await _db.LaboratoryTestSubGroupParameters
                .Include(p => p.Parameter).ThenInclude(pm => pm.ParameterUnit)
                .Where(p => targetSubGroupIds.Contains(p.LaboratoryTestSubGroupID))
                .OrderBy(p => p.Sequence)
                .ToListAsync();

            // 3. Load specification lines from the selected Material Specification
            // ONLY consider lines that match this test explicitly or are unassigned (sl.LaboratoryTestID == null)
            // NEVER grab lines that belong to a DIFFERENT laboratory test!
            var specLines = new List<SpecificationLine>();
            if (specIds.Any())
            {
                specLines = await _db.SpecificationLines
                    .Include(sl => sl.Parameter).ThenInclude(p => p.ParameterUnit)
                    .Include(sl => sl.ParameterUnit)
                    .Where(sl => sl.SpecificationGradeID.HasValue
                        && specIds.Contains(sl.SpecificationGradeID.Value)
                        && (sl.Type == "mechanical" || sl.Type == "general")
                        && sl.ParameterID.HasValue
                        && (!sl.LaboratoryTestID.HasValue
                            || targetLabTestIds.Contains(sl.LaboratoryTestID.Value)
                            || targetSubGroupIds.Contains(sl.LaboratoryTestID.Value)))
                    .ToListAsync();
            }

            // 4. Map parameters. ONE row per parameter: the lines of one parameter only differ by their conditions
            // (size band, heat treatment, product condition, test condition, product size, orientation). Which of them
            // applies is decided by the conditions chosen on the result screen, so the new row starts with the grade
            // default (the line that has no condition). When the parameter only has conditional lines it starts without
            // a limit and the screen fills it in as soon as the conditions are known.
            var linesByParam = specLines
                .Where(sl => sl.ParameterID.HasValue)
                .GroupBy(sl => sl.ParameterID!.Value)
                .ToDictionary(g => g.Key, g => g.OrderBy(sl => sl.ID).ToList());

            static bool HasNoCondition(SpecificationLine l) =>
                !l.DimensionalFactorID.HasValue && !l.HeatTreatmentID.HasValue
                && !l.ProductConditionID1.HasValue && !l.ProductConditionID2.HasValue
                && string.IsNullOrWhiteSpace(l.TestCondition)
                && !l.ProductSizeMasterID.HasValue && !l.SpecimenOrientationID.HasValue;

            void AddParameterRow(ParameterMaster pm, List<SpecificationLine> paramLines, bool reportable)
            {
                var applied = paramLines.FirstOrDefault(HasNoCondition);
                var meta = applied ?? paramLines.FirstOrDefault();
                var formulaExpr = !string.IsNullOrWhiteSpace(meta?.Equation) ? meta!.Equation!.Trim() : pm.Formula;
                var isCalc = !string.IsNullOrWhiteSpace(meta?.Equation) || pm.IsCalculated;
                var unit = pm.ParameterUnit?.Name ?? meta?.ParameterUnit?.Name ?? string.Empty;

                result.Add(new TestResultParameter
                {
                    ParameterID = pm.ID,
                    ParameterName = pm.Name,
                    Unit = unit,
                    Formula = formulaExpr,
                    FormulaExpression = formulaExpr,
                    IsCalculated = isCalc,
                    Value = null,
                    IsAdditional = false,
                    MinValue = applied?.MinValue,
                    MaxValue = applied?.MaxValue,
                    SpecMinValue = applied?.MinValue,
                    SpecMaxValue = applied?.MaxValue,
                    AcceptanceCriteria = applied?.Notes,
                    SpecificationLineID = applied?.ID,
                    ParameterType = pm.ParameterType ?? "Quantitative",
                    DecimalPrecision = pm.DecimalPrecision,
                    IsReportable = reportable
                });
            }

            bool OwnedByThisTest(SpecificationLine sl) =>
                sl.LaboratoryTestID.HasValue
                && (targetLabTestIds.Contains(sl.LaboratoryTestID.Value) || targetSubGroupIds.Contains(sl.LaboratoryTestID.Value));

            // 2b. Check active published Template-Configured layout for this test/subgroup.
            // When a published layout defines Template Configured parameter rows (both dbMasterId rows
            // and custom manual-entry rows such as "Location of Fracture"), seed those rows so every
            // configured row renders as an editable input even before LaboratoryTestSubGroupParameters exist.
            var templateConfiguredRows = new List<(long? MasterId, string Label, string Unit, string InputType)>();
            if (targetSubGroupIds.Any() || targetLabTestIds.Any())
            {
                var publishedLayouts = await _db.TestLayoutTemplates
                    .Where(t => t.IsActive && t.Status == "Published" && (
                        (t.LaboratoryTestSubGroupID.HasValue && targetSubGroupIds.Contains(t.LaboratoryTestSubGroupID.Value)) ||
                        (t.LaboratoryTestID.HasValue && targetLabTestIds.Contains(t.LaboratoryTestID.Value))))
                    .OrderByDescending(t => t.LaboratoryTestSubGroupID.HasValue && targetSubGroupIds.Contains(t.LaboratoryTestSubGroupID.Value))
                    .ThenByDescending(t => t.IsDefault)
                    .ThenByDescending(t => t.ID)
                    .Select(t => t.LayoutConfigJson)
                    .FirstOrDefaultAsync();

                if (!string.IsNullOrWhiteSpace(publishedLayouts))
                {
                    try
                    {
                        using var doc = System.Text.Json.JsonDocument.Parse(publishedLayouts);
                        if (doc.RootElement.TryGetProperty("sections", out var secs) && secs.ValueKind == System.Text.Json.JsonValueKind.Array)
                        {
                            foreach (var sec in secs.EnumerateArray())
                            {
                                if (sec.TryGetProperty("config", out var cfg) && cfg.ValueKind == System.Text.Json.JsonValueKind.Object)
                                {
                                    if (cfg.TryGetProperty("enabled", out var en) && en.ValueKind == System.Text.Json.JsonValueKind.False)
                                        continue;
                                    var sType = sec.TryGetProperty("type", out var tp) ? (tp.GetString() ?? "").Trim().ToLowerInvariant() : "";
                                    if (sType is not ("parameter" or "param" or "specimen" or "spm"))
                                        continue;
                                    var dm = cfg.TryGetProperty("sectionDataMode", out var dmp) ? (dmp.GetString() ?? "").Trim().ToLowerInvariant() : "";
                                    if (dm is not ("template" or "template_configured"))
                                        continue;
                                    if (cfg.TryGetProperty("tableRows", out var tRows) && tRows.ValueKind == System.Text.Json.JsonValueKind.Array)
                                    {
                                        foreach (var r in tRows.EnumerateArray())
                                        {
                                            if (r.TryGetProperty("visible", out var v) && v.ValueKind == System.Text.Json.JsonValueKind.False)
                                                continue;
                                            var bindMode = r.TryGetProperty("bindingMode", out var bm) ? (bm.GetString() ?? "").Trim().ToLowerInvariant() : "";
                                            if (bindMode == "static")
                                                continue;
                                            long? masterId = null;
                                            if (r.TryGetProperty("dbMasterId", out var mid) && mid.ValueKind == System.Text.Json.JsonValueKind.Number && mid.TryGetInt64(out var idVal) && idVal > 0)
                                                masterId = idVal;
                                            var lbl = r.TryGetProperty("label", out var lp) ? (lp.GetString() ?? "").Trim() : "";
                                            var unit = r.TryGetProperty("unit", out var up) ? (up.GetString() ?? "").Trim() : "";
                                            var inputType = r.TryGetProperty("inputType", out var itp) ? (itp.GetString() ?? "").Trim() : "";
                                            if (masterId.HasValue || !string.IsNullOrWhiteSpace(lbl))
                                            {
                                                bool already = masterId.HasValue
                                                    ? templateConfiguredRows.Any(x => x.MasterId == masterId)
                                                    : templateConfiguredRows.Any(x => !x.MasterId.HasValue && string.Equals(x.Label, lbl, StringComparison.OrdinalIgnoreCase));
                                                if (!already)
                                                    templateConfiguredRows.Add((masterId, lbl, unit == "—" ? "" : unit, inputType));
                                            }
                                        }
                                    }
                                }
                            }
                        }
                    }
                    catch { /* ignore malformed JSON */ }
                }
            }

            if (labTestSubGroupParams.Any())
            {
                // The parameters configured on the test are the source of truth; spec lines only supply their limits
                foreach (var sgp in labTestSubGroupParams)
                {
                    var pm = sgp.Parameter;
                    if (pm == null || result.Any(r => r.ParameterID == pm.ID)) continue;
                    AddParameterRow(pm, linesByParam.TryGetValue(pm.ID, out var own) ? own : new List<SpecificationLine>(), sgp.IsReportable);
                }

                // Parameters the grade explicitly maps to this test but the test master does not list
                foreach (var group in specLines.Where(OwnedByThisTest).Where(sl => sl.Parameter != null).GroupBy(sl => sl.ParameterID!.Value))
                {
                    if (result.Any(r => r.ParameterID == group.Key)) continue;
                    AddParameterRow(group.First().Parameter!, group.OrderBy(sl => sl.ID).ToList(), true);
                }
            }
            else if (templateConfiguredRows.Any())
            {
                // Published Template Configured layout defines the exact rows for this test
                var masterIds = templateConfiguredRows.Where(x => x.MasterId.HasValue).Select(x => x.MasterId!.Value).Distinct().ToList();
                var templateMasters = masterIds.Any()
                    ? await _db.ParameterMasters
                        .Include(pm => pm.ParameterUnit)
                        .Where(pm => masterIds.Contains(pm.ID))
                        .ToDictionaryAsync(pm => pm.ID)
                    : new Dictionary<long, ParameterMaster>();

                foreach (var row in templateConfiguredRows)
                {
                    if (row.MasterId.HasValue)
                    {
                        if (!templateMasters.TryGetValue(row.MasterId.Value, out var pm) || result.Any(r => r.ParameterID == pm.ID)) continue;
                        AddParameterRow(pm, linesByParam.TryGetValue(pm.ID, out var own) ? own : new List<SpecificationLine>(), true);
                    }
                    else if (!string.IsNullOrWhiteSpace(row.Label) && !result.Any(r => r.ParameterID == 0 && string.Equals(r.ParameterName, row.Label, StringComparison.OrdinalIgnoreCase)))
                    {
                        result.Add(new TestResultParameter
                        {
                            ParameterID = 0,
                            ParameterName = row.Label,
                            Unit = row.Unit,
                            Value = null,
                            IsAdditional = false,
                            ParameterType = string.Equals(row.InputType, "Decimal", StringComparison.OrdinalIgnoreCase) || string.Equals(row.InputType, "Number", StringComparison.OrdinalIgnoreCase)
                                ? "Quantitative"
                                : "Qualitative",
                            IsReportable = true
                        });
                    }
                }
            }
            else
            {
                // No parameters configured in the test master: use the grade lines of this test, else the unassigned ones
                var applicableSpecLines = specLines.Where(OwnedByThisTest).ToList();
                if (!applicableSpecLines.Any())
                {
                    applicableSpecLines = specLines.Where(sl => !sl.LaboratoryTestID.HasValue).ToList();

                    // When falling back to unassigned grade lines (e.g. Brinell Hardness Test on a multi-test grade
                    // like ASTM A335 P91 that contains Tensile + Brinell + Vickers + Rockwell lines), narrow strictly
                    // to the domain keyword of this test/subgroup so unrelated parameters are not polluted into the test.
                    var testContext = $"{labTestName} {subGroup?.Name} {labTest?.Name}".ToLowerInvariant();
                    var domainKeywords = new[]
                    {
                        "brinell", "vickers", "rockwell", "knoop", "shore", "micro-hardness", "microhardness",
                        "charpy", "izod", "impact", "bend", "flattening", "flaring", "tensile", "hardness"
                    };
                    foreach (var kw in domainKeywords)
                    {
                        if (!testContext.Contains(kw)) continue;
                        var matchedByDomain = applicableSpecLines
                            .Where(sl => sl.Parameter != null &&
                                !string.IsNullOrWhiteSpace(sl.Parameter.Name) &&
                                sl.Parameter.Name.ToLowerInvariant().Contains(kw))
                            .ToList();
                        if (matchedByDomain.Any())
                        {
                            applicableSpecLines = matchedByDomain;
                            break;
                        }
                    }
                }

                foreach (var group in applicableSpecLines.Where(sl => sl.Parameter != null).GroupBy(sl => sl.ParameterID!.Value))
                {
                    if (result.Any(r => r.ParameterID == group.Key)) continue;
                    AddParameterRow(group.First().Parameter!, group.OrderBy(sl => sl.ID).ToList(), true);
                }
            }

            // Warn if no parameters found
            if (!result.Any())
            {
                warnings.Add($"No parameters defined in specification or master for '{labTestName}'. Configure test parameters or specification setup.");
            }

            return result;
        }

        /// <summary>
        /// Gap 6: Check planned quantity vs available specimens and add warnings
        /// </summary>
        private async Task AddQuantityWarnings(SampleTestPlan plan, long sampleId, List<string> warnings)
        {
            var cuttingSample = await _db.CuttingChargeSamples
                .Include(cs => cs.CuttingChargeDetails)
                .FirstOrDefaultAsync(cs => cs.SampleID == sampleId);

            if (cuttingSample == null) return; // No preparation yet — skip

            var availableSpecimens = cuttingSample.CuttingChargeDetails?.Sum(d => d.Quantity) ?? 0;

            var totalPlannedQuantity = plan.GeneralTests
                .SelectMany(gt => gt.Methods)
                .Sum(m => m.Quantity);

            if (totalPlannedQuantity > availableSpecimens && availableSpecimens > 0)
            {
                warnings.Add($"Planned quantity ({totalPlannedQuantity}) exceeds available specimens ({availableSpecimens}). Verify specimen preparation.");
            }
        }

        private async Task<string> GetSpecificationNameWithGrade(long gradeId)
        {
            var grade = await (from g in _db.SpecificationGrades
                               join h in _db.SpecificationHeaders
                                   on g.SpecificationHeaderID equals h.ID
                               join mc in _db.MetalClassificationMasters on g.MetalClassificationID equals mc.ID into mcGroup
                               from mc in mcGroup.DefaultIfEmpty()
                               where g.ID == gradeId
                               select new
                               {
                                   Grade = h.AliasName + "-" + g.Grade + (mc != null ? ("-" + mc.Name) : ""),
                               })
                    .FirstOrDefaultAsync();

            return grade?.Grade ?? string.Empty;
        }

        private string CalculateSampleStatus(List<string> statuses)
        {
            if (statuses == null || statuses.Count == 0)
                return "Pending";

            // All verified
            if (statuses.All(s => s == "Verified"))
                return "Verified";

            // All completed or verified (mix)
            if (statuses.All(s => s == "Completed" || s == "Verified" || s == "PendingVerification"))
            {
                if (statuses.Any(s => s == "PendingVerification"))
                    return "Pending Verification";
                return "Completed";
            }

            // Any test rejected
            if (statuses.Any(s => s == "VerificationRejected"))
                return "Verification Rejected";

            // Any test in progress
            if (statuses.Any(s => s == "Started" || s == "In Progress" || s == "In-Progress"))
                return "In Progress";

            // Any test is long-term
            if (statuses.Any(s => s == "Long-Term"))
                return "Long-Term Testing";

            // Default fallback
            return "Pending";
        }


        public async Task<TestConfigurationValidationResultDto> ValidateTestConfiguration(long headerId)
        {
            var result = new TestConfigurationValidationResultDto { IsValid = true };
            var header = await _db.TestResultHeaders
                .Include(h => h.Parameters)
                .FirstOrDefaultAsync(h => h.ID == headerId);

            if (header == null)
            {
                result.IsValid = false;
                result.Errors.Add("Test result header not found.");
                return result;
            }

            // 1. Parameter count check
            if (!header.Parameters.Any())
            {
                result.IsValid = false;
                result.Errors.Add("No parameters configured for this test. Please load or add parameters first.");
            }

            // 2. Equipment check
            bool hasEquipment = false;
            if (!string.IsNullOrWhiteSpace(header.EquipmentIdsJson))
            {
                try
                {
                    var ids = System.Text.Json.JsonSerializer.Deserialize<List<long>>(header.EquipmentIdsJson);
                    hasEquipment = ids != null && ids.Any();
                }
                catch { }
            }
            if (!hasEquipment && header.EquipmentID.HasValue && header.EquipmentID.Value > 0)
            {
                hasEquipment = true;
            }

            if (!hasEquipment)
            {
                result.IsValid = false;
                result.Errors.Add("Equipment has not been assigned for this test. Please select calibrated equipment before starting.");
            }

            // 3. Preparation prerequisite check
            var sample = await _db.SampleDetails
                .Include(s => s.TestPlans)
                    .ThenInclude(tp => tp.GeneralTests)
                        .ThenInclude(gt => gt.Methods)
                .Include(s => s.TestPlans)
                    .ThenInclude(tp => tp.ChemicalTests)
                        .ThenInclude(ct => ct.Methods)
                .FirstOrDefaultAsync(s => s.ID == header.SampleID);

            // Family IDs: header stores the parent lab test, while plan/methods may reference
            // subgroup or analysis-type IDs — match across the whole test family
            var testFamilyIds = new HashSet<long> { header.LaboratoryTestID };
            foreach (var sgId in await _db.LaboratoryTestSubGroups.Where(sg => sg.LaboratoryTestID == header.LaboratoryTestID).Select(sg => sg.ID).ToListAsync())
                testFamilyIds.Add(sgId);
            var famSubIds = testFamilyIds.ToList();
            foreach (var atId in await _db.LaboratoryTestAnalysisTypes.Where(at => famSubIds.Contains(at.LaboratoryTestSubGroupID)).Select(at => at.ID).ToListAsync())
                testFamilyIds.Add(atId);

            if (sample != null)
            {
                var matchingGeneralMethod = sample.TestPlans
                    .Where(tp => header.TestPlanID == 0 || tp.ID == header.TestPlanID)
                    .SelectMany(tp => tp.GeneralTests)
                    .Where(gt => (gt.LaboratoryTestSubGroupID.HasValue && testFamilyIds.Contains(gt.LaboratoryTestSubGroupID.Value)) || gt.Methods.Any(m => !m.Cancel && testFamilyIds.Contains(m.LaboratoryTestID)))
                    .SelectMany(gt => gt.Methods)
                    .FirstOrDefault(m => !m.Cancel && (header.TestID == null || m.ID == header.TestID.Value || testFamilyIds.Contains(m.LaboratoryTestID)));

                var matchingChemMethod = sample.TestPlans
                    .Where(tp => header.TestPlanID == 0 || tp.ID == header.TestPlanID)
                    .SelectMany(tp => tp.ChemicalTests)
                    .Where(ct => (ct.LaboratoryTestAnalysisTypeID.HasValue && testFamilyIds.Contains(ct.LaboratoryTestAnalysisTypeID.Value)) || ct.Methods.Any(m => !m.Cancel && testFamilyIds.Contains(m.LaboratoryTestAnalysisTypeID)))
                    .SelectMany(ct => ct.Methods)
                    .FirstOrDefault(m => !m.Cancel && (header.TestID == null || m.ID == header.TestID.Value || testFamilyIds.Contains(m.LaboratoryTestAnalysisTypeID)));

                bool prepReq = (matchingGeneralMethod != null && matchingGeneralMethod.PreparationRequired)
                    || (matchingChemMethod != null && matchingChemMethod.PreparationRequired);

                if (prepReq)
                {
                    long plannedMethodId = matchingGeneralMethod?.ID ?? matchingChemMethod?.ID ?? 0;
                    var prepItem = await _db.SamplePreparationTestItems
                        .FirstOrDefaultAsync(ti => ti.SampleID == header.SampleID
                            && ti.IsActive
                            && ((plannedMethodId > 0 && ti.PlannedTestMethodID == plannedMethodId)
                                || testFamilyIds.Contains(ti.LaboratoryTestID)));

                    if (prepItem == null || (prepItem.Status != "Completed" && prepItem.Status != "QCVerified"))
                    {
                        result.IsValid = false;
                        result.Errors.Add($"Sample preparation is required for this test and is currently in '{(prepItem?.Status ?? "Not Initiated")}' status. Preparation must be completed before starting test.");
                    }
                }
            }

            // 4. Environmental monitoring warnings
            if (!header.RoomTemperature.HasValue || !header.RoomHumidity.HasValue)
            {
                result.Warnings.Add("Room temperature / humidity has not been recorded for this test session yet.");
            }

            return result;
        }

        public async Task<StartTestResponse> StartTest(long Id)
        {
            var header = await _db.TestResultHeaders.FindAsync(Id);
            if (header == null)
                throw new Exception("Test Result Header not found.");

            var response = new StartTestResponse { Success = true };

            // Check preparation status — warn but don't block
            var sample = await _db.SampleDetails
                .Include(s => s.TestPlans)
                    .ThenInclude(tp => tp.GeneralTests)
                        .ThenInclude(gt => gt.Methods)
                .Include(s => s.TestPlans)
                    .ThenInclude(tp => tp.ChemicalTests)
                        .ThenInclude(ct => ct.Methods)
                .FirstOrDefaultAsync(s => s.ID == header.SampleID);

            // Test-specific preparation execution guard (Phase 7 Mandate)
            // Family IDs: header stores the parent lab test, while plan/methods may reference
            // subgroup or analysis-type IDs — match across the whole test family
            var testFamilyIds = new HashSet<long> { header.LaboratoryTestID };
            foreach (var sgId in await _db.LaboratoryTestSubGroups.Where(sg => sg.LaboratoryTestID == header.LaboratoryTestID).Select(sg => sg.ID).ToListAsync())
                testFamilyIds.Add(sgId);
            var famSubIds = testFamilyIds.ToList();
            foreach (var atId in await _db.LaboratoryTestAnalysisTypes.Where(at => famSubIds.Contains(at.LaboratoryTestSubGroupID)).Select(at => at.ID).ToListAsync())
                testFamilyIds.Add(atId);

            if (sample != null)
            {
                var matchingGeneralMethod = sample.TestPlans
                    .Where(tp => header.TestPlanID == 0 || tp.ID == header.TestPlanID)
                    .SelectMany(tp => tp.GeneralTests)
                    .Where(gt => (gt.LaboratoryTestSubGroupID.HasValue && testFamilyIds.Contains(gt.LaboratoryTestSubGroupID.Value)) || gt.Methods.Any(m => !m.Cancel && testFamilyIds.Contains(m.LaboratoryTestID)))
                    .SelectMany(gt => gt.Methods)
                    .FirstOrDefault(m => !m.Cancel && (header.TestID == null || m.ID == header.TestID.Value || testFamilyIds.Contains(m.LaboratoryTestID)));

                var matchingChemMethod = sample.TestPlans
                    .Where(tp => header.TestPlanID == 0 || tp.ID == header.TestPlanID)
                    .SelectMany(tp => tp.ChemicalTests)
                    .Where(ct => (ct.LaboratoryTestAnalysisTypeID.HasValue && testFamilyIds.Contains(ct.LaboratoryTestAnalysisTypeID.Value)) || ct.Methods.Any(m => !m.Cancel && testFamilyIds.Contains(m.LaboratoryTestAnalysisTypeID)))
                    .SelectMany(ct => ct.Methods)
                    .FirstOrDefault(m => !m.Cancel && (header.TestID == null || m.ID == header.TestID.Value || testFamilyIds.Contains(m.LaboratoryTestAnalysisTypeID)));

                bool thisTestPrepRequired = (matchingGeneralMethod != null && matchingGeneralMethod.PreparationRequired)
                    || (matchingChemMethod != null && matchingChemMethod.PreparationRequired);

                if (thisTestPrepRequired)
                {
                    long plannedMethodId = matchingGeneralMethod?.ID ?? matchingChemMethod?.ID ?? 0;

                    var prepItem = await _db.SamplePreparationTestItems
                        .FirstOrDefaultAsync(ti => ti.SampleID == header.SampleID
                            && ti.IsActive
                            && ((plannedMethodId > 0 && ti.PlannedTestMethodID == plannedMethodId)
                                || testFamilyIds.Contains(ti.LaboratoryTestID)));

                    if (prepItem == null || (prepItem.Status != "Completed" && prepItem.Status != "QCVerified"))
                    {
                        var statusStr = prepItem?.Status ?? "Not Initiated";
                        throw new InvalidOperationException($"Cannot start test. Sample preparation for this test is required and currently in '{statusStr}' status. Specimen preparation must be completed before test execution can begin.");
                    }
                }
            }

            // Status guard: only Pending or VerificationRejected tests can be started
            if (header.Status != "Pending" && header.Status != "VerificationRejected")
                throw new InvalidOperationException($"Cannot start test in '{header.Status}' status. Only 'Pending' or 'VerificationRejected' tests can be started.");

            // Allow test to start regardless of preparation status
            header.Status = "Started";
            header.StartedAt = DateTime.UtcNow;
            header.TestStartTime = DateTime.UtcNow;
            header.StartedBy = loggedInUser.EmployeeID;
            header.PerformedById = loggedInUser.EmployeeID;
            header.PerformedByName = loggedInUser.Name;

            // Capture lab environment at test start time (ISO 17025)
            try
            {
                // Try room-specific capture first (via equipment → lab room → daily record)
                if (header.EquipmentIdsJson != null)
                {
                    try
                    {
                        var equipIds = System.Text.Json.JsonSerializer.Deserialize<List<long>>(header.EquipmentIdsJson);
                        if (equipIds?.Any() == true)
                        {
                            var equipment = await _db.EquipmentMasters.FirstOrDefaultAsync(e => e.ID == equipIds.First());
                            if (equipment?.LabRoomID != null)
                            {
                                header.LabRoomId = equipment.LabRoomID;

                                // Find today's daily record for this room
                                var dailyRecord = await _db.EnvironmentDailyRecords
                                    .Where(d => d.IsActive && d.RecordDate.Date == DateTime.UtcNow.Date
                                        && d.EnvironmentMonitoring!.LabRoomId == equipment.LabRoomID)
                                    .OrderByDescending(d => d.RecordDate)
                                    .FirstOrDefaultAsync();

                                if (dailyRecord != null)
                                {
                                    header.RoomTemperature = dailyRecord.Temperature;
                                    header.RoomHumidity = dailyRecord.Humidity;
                                }
                            }
                        }
                    }
                    catch { /* Equipment parsing failed — fallback below */ }
                }

                // Fallback: latest monitoring record for today (any room)
                if (header.RoomTemperature == null)
                {
                    var latestEnv = await _db.NablEnvironmentMonitorings
                        .Where(e => e.IsActive && !e.IsObsolete && e.MonitoringDate != null
                            && e.MonitoringDate.Value.Date == DateTime.UtcNow.Date)
                        .OrderByDescending(e => e.MonitoringDate)
                        .FirstOrDefaultAsync();

                    if (latestEnv != null)
                    {
                        header.RoomTemperature = latestEnv.Temperature;
                        header.RoomHumidity = latestEnv.Humidity;
                    }
                }
            }
            catch { /* Environment capture is best-effort, don't block test start */ }

            await _db.SaveChangesAsync();

            // Update sample status to TESTING_IN_PROGRESS (first test started for this sample)
            if (sample != null)
            {
                var anyOtherStarted = await _db.TestResultHeaders
                    .AnyAsync(h => h.SampleID == sample.ID && h.ID != Id
                        && h.Status != "Pending" && h.IsActive);

                // Only set TESTING_IN_PROGRESS if this is the first test being started
                if (!anyOtherStarted)
                {
                    await _sampleStatusService.ForceAutoStatusAsync(
                        sample.ID, SampleStatus.TESTING_IN_PROGRESS, loggedInUser.EmployeeID);
                }
            }

            // Return timing info + save performed by name
            var employee = await _db.EmployeeMasters.FindAsync(loggedInUser.EmployeeID);
            header.PerformedByName = employee?.Name ?? "";
            await _db.SaveChangesAsync();

            response.TestStartTime = header.TestStartTime;
            response.PerformedByName = header.PerformedByName;

            return response;
        }

        public async Task<CompleteTestResponse> CompleteTest(long Id)
        {
            var response = new CompleteTestResponse();
            var trx = await _db.Database.BeginTransactionAsync();
            try
            {
                var header = await _db.TestResultHeaders
                    .Include(h => h.Parameters)
                    .FirstOrDefaultAsync(h => h.ID == Id);

                if (header == null)
                    throw new Exception("Test Result Header not found.");

                // Status guard: only Started or In-Progress tests can be completed
                if (header.Status != "Started" && header.Status != "In-Progress" && header.Status != "In Progress")
                    throw new InvalidOperationException($"Cannot complete test in '{header.Status}' status. Only 'Started' or 'In-Progress' tests can be completed.");

                // Validate parameter values completeness (scoped to active layout when Template Configured or Reading-grid layout)
                var hasRecordedReadings = await _db.TestResultReadings
                    .AnyAsync(r => r.TestResultHeaderID == header.ID && !r.IsVoided);

                var paramsToValidate = header.Parameters.ToList();
                bool isReadingOnlyLayout = false;

                string? layoutJson = header.LayoutSnapshotJson;
                if (string.IsNullOrWhiteSpace(layoutJson) && header.LayoutTemplateId.HasValue)
                {
                    layoutJson = await _db.TestLayoutTemplates
                        .Where(t => t.ID == header.LayoutTemplateId.Value)
                        .Select(t => t.LayoutConfigJson)
                        .FirstOrDefaultAsync();
                }

                if (!string.IsNullOrWhiteSpace(layoutJson))
                {
                    try
                    {
                        using var doc = System.Text.Json.JsonDocument.Parse(layoutJson);
                        if (doc.RootElement.TryGetProperty("sections", out var secs) && secs.ValueKind == System.Text.Json.JsonValueKind.Array)
                        {
                            bool hasParamOrSpm = false;
                            bool hasReadingOrLoc = false;
                            var templateRowIds = new HashSet<long>();
                            var templateRowNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                            bool isTemplateMode = false;

                            foreach (var sec in secs.EnumerateArray())
                            {
                                if (sec.TryGetProperty("config", out var cfg) && cfg.ValueKind == System.Text.Json.JsonValueKind.Object)
                                {
                                    if (cfg.TryGetProperty("enabled", out var en) && en.ValueKind == System.Text.Json.JsonValueKind.False)
                                        continue;
                                }
                                var sType = sec.TryGetProperty("type", out var tp) ? (tp.GetString() ?? "").Trim().ToLowerInvariant() : "";
                                if (sType is "parameter" or "param" or "specimen" or "spm")
                                {
                                    hasParamOrSpm = true;
                                    if (sec.TryGetProperty("config", out var secCfg) && secCfg.ValueKind == System.Text.Json.JsonValueKind.Object)
                                    {
                                        var dm = secCfg.TryGetProperty("sectionDataMode", out var dmp) ? (dmp.GetString() ?? "").Trim().ToLowerInvariant() : "";
                                        if (dm is "template" or "template_configured")
                                        {
                                            isTemplateMode = true;
                                            if (secCfg.TryGetProperty("tableRows", out var tRows) && tRows.ValueKind == System.Text.Json.JsonValueKind.Array)
                                            {
                                                foreach (var r in tRows.EnumerateArray())
                                                {
                                                    if (r.TryGetProperty("visible", out var v) && v.ValueKind == System.Text.Json.JsonValueKind.False) continue;
                                                    if (r.TryGetProperty("dbMasterId", out var mid) && mid.ValueKind == System.Text.Json.JsonValueKind.Number && mid.TryGetInt64(out var idVal))
                                                        templateRowIds.Add(idVal);
                                                    if (r.TryGetProperty("dbMasterName", out var mn) && mn.ValueKind == System.Text.Json.JsonValueKind.String && !string.IsNullOrWhiteSpace(mn.GetString()))
                                                        templateRowNames.Add(mn.GetString()!.Trim());
                                                    if (r.TryGetProperty("label", out var lbl) && lbl.ValueKind == System.Text.Json.JsonValueKind.String && !string.IsNullOrWhiteSpace(lbl.GetString()))
                                                        templateRowNames.Add(lbl.GetString()!.Trim());
                                                }
                                            }
                                        }
                                    }
                                }
                                else if (sType is "reading" or "location" or "loc" or "traverse" or "case_depth")
                                {
                                    hasReadingOrLoc = true;
                                }
                            }

                            if (!hasParamOrSpm && hasReadingOrLoc)
                            {
                                isReadingOnlyLayout = true;
                            }
                            else if (isTemplateMode && (templateRowIds.Count > 0 || templateRowNames.Count > 0))
                            {
                                var scoped = header.Parameters.Where(p =>
                                    templateRowIds.Contains(p.ParameterID) ||
                                    (!string.IsNullOrWhiteSpace(p.ParameterName) && templateRowNames.Contains(p.ParameterName.Trim()))).ToList();
                                if (scoped.Any())
                                    paramsToValidate = scoped;
                            }
                        }
                    }
                    catch
                    {
                        // Ignore malformed layout JSON and fall back to default validation
                    }
                }

                if (isReadingOnlyLayout)
                {
                    var hasAnyRecordedParam = header.Parameters.Any(p =>
                        p.Value != null || !string.IsNullOrWhiteSpace(p.Remarks) || !string.IsNullOrWhiteSpace(p.ResultStatus));
                    if (!hasRecordedReadings && !hasAnyRecordedParam)
                    {
                        throw new InvalidOperationException("Cannot complete test. Please record readings before completing the test.");
                    }
                }
                else
                {
                    var textResultIds = await LoadTextResultParameterIdsAsync(paramsToValidate.Select(x => x.ParameterID));
                    bool HasRecordedValue(TestResultParameter p)
                    {
                        var lowerName = (p.ParameterName ?? "").Trim().ToLowerInvariant();
                        bool isText = (p.ParameterType != null && (p.ParameterType.Equals("Qualitative", StringComparison.OrdinalIgnoreCase) || p.ParameterType.Equals("Reported", StringComparison.OrdinalIgnoreCase)))
                            || textResultIds.Contains(p.ParameterID)
                            || p.ParameterID == 0
                            || lowerName.Contains("specimen type")
                            || lowerName.Contains("type of specimen")
                            || lowerName.Contains("specimen size")
                            || lowerName.Contains("size of specimen")
                            || lowerName.Contains("location of fracture");
                        return isText
                            ? (p.Value != null || !string.IsNullOrWhiteSpace(p.Remarks) || !string.IsNullOrWhiteSpace(p.ResultStatus))
                            : (p.Value != null);
                    }

                    // Validate per unique (ParameterID, Name-for-custom, SpecimenIndex) slot so a legacy duplicate row with null value
                    // cannot block completion when the same specimen slot already has a recorded value.
                    var missingSlots = paramsToValidate
                        .GroupBy(p => new
                        {
                            p.ParameterID,
                            CustomKey = p.ParameterID > 0 ? string.Empty : (p.ParameterName ?? string.Empty).Trim().ToLowerInvariant(),
                            SpecIdx = p.SpecimenIndex ?? 0
                        })
                        .Where(grp => !grp.Any(HasRecordedValue))
                        .Select(grp => grp.First().ParameterName)
                        .Where(n => !string.IsNullOrWhiteSpace(n))
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToList();

                    if (missingSlots.Any())
                    {
                        var missingNames = string.Join(", ", missingSlots);
                        throw new InvalidOperationException($"Cannot complete test. The following parameters have not been recorded: {missingNames}. All parameters must have recorded values before completing test.");
                    }
                }

                // --- Preparation Validation ---
                var sampleForPrep = await _db.SampleDetails
                    .Include(s => s.TestPlans)
                        .ThenInclude(tp => tp.GeneralTests)
                            .ThenInclude(gt => gt.Methods)
                    .Include(s => s.TestPlans)
                        .ThenInclude(tp => tp.ChemicalTests)
                            .ThenInclude(ct => ct.Methods)
                    .FirstOrDefaultAsync(s => s.ID == header.SampleID);

                var isPrepNeeded = sampleForPrep != null && sampleForPrep.TestPlans.Any(tp =>
                    tp.GeneralTests.Any(gt => gt.Methods.Any(m => !m.Cancel && m.PreparationRequired)) ||
                    tp.ChemicalTests.Any(ct => ct.Methods.Any(m => !m.Cancel && m.PreparationRequired)));

                if (isPrepNeeded)
                {
                    var prepExists = await _db.CuttingChargeSamples
                        .AnyAsync(cs => cs.SampleID == header.SampleID);
                    header.PreparationDataMissing = !prepExists;
                }

                // Ensure latest calculations and evaluations are executed
                await RecalculateAllParameters(header.ID);
                header.IsOverallPass = EvaluateOverallPass(header);

                header.Status = "Completed";
                header.CompletedAt = DateTime.UtcNow;
                header.TestEndTime = DateTime.UtcNow;
                header.ModifiedBy = loggedInUser.EmployeeID;

                // ---------------------------------
                // Long-Term Test Status Resolution
                // ---------------------------------
                var longTermTests = await _db.LongTermTests
                    .Where(x => x.TestResultHeaderID == header.ID)
                    .ToListAsync();

                if (longTermTests.Any())
                {
                    foreach (var ltt in longTermTests)
                    {
                        if (!header.StartedAt.HasValue)
                            continue;

                        var elapsedHours =
                            (DateTime.UtcNow - header.StartedAt.Value).TotalHours;

                        if (elapsedHours >= ltt.DurationHours)
                        {
                            ltt.Status = "Completed";
                            ltt.EndedAt = DateTime.UtcNow;
                        }
                        else
                        {
                            ltt.Status = "Force Completed";
                            ltt.EndedAt = DateTime.UtcNow;
                        }
                    }
                }

                await _db.SaveChangesAsync();

                var completedStatuses = new[] { "Completed", "PendingVerification", "Verified" };
                bool hasPendingTests = await _db.TestResultHeaders.AnyAsync(h =>
                    h.SampleID == header.SampleID &&
                    h.IsActive &&
                    !completedStatuses.Contains(h.Status));

                // -----------------------------
                // LAST TEST COMPLETED | No Pending Test
                // -----------------------------
                if (!hasPendingTests)
                {
                    var sample = await _db.SampleDetails.FindAsync(header.SampleID);
                    if (sample == null)
                        throw new Exception("Sample not found.");

                    sample.IsTestingCompleted = true;
                    sample.TestingCompletedOn = DateTime.UtcNow;

                    await _db.SaveChangesAsync();

                    await _sampleStatusService.ForceAutoStatusAsync(
                        sample.ID,
                        SampleStatus.TESTING_COMPLETED,
                        loggedInUser.EmployeeID
                    );

                    // Auto-create Report Header (if not exists)
                    var existingReport = await _db.ReportHeaders
                        .FirstOrDefaultAsync(r => r.SampleID == sample.ID && r.IsActive);

                    if (existingReport == null)
                    {
                        var report = new ReportHeader
                        {
                            SampleID = sample.ID,
                            CertificateNo = header.CertificateNo,
                            Status = "Pending",
                            CreatedOn = DateTime.UtcNow,
                            CreatedBy = loggedInUser.EmployeeID,
                            IsActive = true
                        };

                        _db.ReportHeaders.Add(report);
                        await _db.SaveChangesAsync();
                    }

                    await CheckAndUpdateInwardTestingStatusAsync(sample.InwardID);
                }

                await trx.CommitAsync();

                // Return timing and pass/fail info
                response.TestEndTime = header.TestEndTime ?? header.CompletedAt;
                var employee = await _db.EmployeeMasters.FindAsync(loggedInUser.EmployeeID);
                response.PerformedByName = employee?.Name ?? "";
                response.IsOverallPass = header.IsOverallPass;
            }
            catch (Exception)
            {
                await trx.RollbackAsync();
                throw;
            }
            return response;
        }

        /// <summary>
        /// Checks inward-level testing status (informational only)
        /// Note: Price calculation is triggered separately after report approval, not during testing completion
        /// </summary>
        private async Task CheckAndUpdateInwardTestingStatusAsync(long inwardId)
        {
            // Get all samples for this inward
            var samples = await _db.SampleDetails
                .Where(s => s.InwardID == inwardId && s.IsActive)
                .ToListAsync();

            if (!samples.Any())
                return;

            // Count testing status (informational tracking only)
            var totalSamples = samples.Count;
            var completedSamples = samples.Count(s => s.IsTestingCompleted);
            
            // Determine inward testing status (informational only)
            bool isTestingPartial = completedSamples > 0 && completedSamples < totalSamples;
            bool isTestingCompleted = completedSamples == totalSamples;

            // Log status for informational purposes
            if (isTestingPartial)
            {
                _logger.LogInformation("Inward {InwardID} has partial testing status: {Completed}/{Total} samples completed", 
                    inwardId, completedSamples, totalSamples);
            }
            else if (isTestingCompleted)
            {
                _logger.LogInformation("Inward {InwardID} has completed testing: {Completed}/{Total} samples completed", 
                    inwardId, completedSamples, totalSamples);
            }

            // Note: Price calculation will be triggered after report approval (FINAL_REPORT_APPROVED)
            // This method only tracks status, does NOT trigger price calculation
        }

        public async Task MoveToLongTerm(MoveToLongTermDto dto)
        {
            if (dto == null || dto.HeaderId <= 0)
                throw new Exception("Invalid input data");

            var header = await _db.TestResultHeaders.FindAsync(dto.HeaderId);
            if (header == null) throw new KeyNotFoundException($"HeaderId {dto.HeaderId} not found");

            var lt = new LongTermTest
            {
                TestResultHeaderID = header.ID,
                SampleID = header.SampleID,
                DurationHours = dto.DurationHours,
                StartedAt = DateTime.UtcNow,
                Status = "Running",
                CreatedBy = loggedInUser.EmployeeID,
                CreatedOn = DateTime.UtcNow
            };

            _db.LongTermTests.Add(lt);

            // mark header status appropriately
            header.Status = "Long-Term";
            _db.TestResultHeaders.Update(header);

            await _db.SaveChangesAsync();

        }

        public async Task<PagedResponse<object>> GetLongTermList(PageFilter filter)
        {
            var companyCode = loggedInUser.CompanyCode;

            // --------------------------------------------------------
            // Base Query: LongTermTests + Sample + Laboratory Test
            // --------------------------------------------------------
            var query =
                from lt in _db.LongTermTests
                join header in _db.TestResultHeaders
                    on lt.TestResultHeaderID equals header.ID
                join sample in _db.SampleDetails
                    on header.SampleID equals sample.ID
                join inward in _db.SampleInwards
                    on sample.InwardID equals inward.ID
                join labTest in _db.LaboratoryTests
                    on header.LaboratoryTestID equals labTest.ID
                where lt.IsActive && inward.CompanyCode == companyCode
                select new
                {
                    lt.ID,
                    headerId = lt.TestResultHeaderID,
                    header.SampleID,
                    sample.SampleNo,
                    TestName = labTest.Name,
                    lt.DurationHours,
                    lt.StartedAt,
                    lt.EndedAt,
                    lt.Status,
                    CaseNo = inward.CaseNo,
                    Readings = _db.LongTermRecords.Where(x => x.LongTermTestID == lt.ID).ToList(),
                    Customer = inward.Customer != null ? inward.Customer.Name : string.Empty,
                    Material = sample.MetalClassificationID != null
                        ? _db.MetalClassificationMasters.Where(m => m.ID == sample.MetalClassificationID).Select(x => x.Name).FirstOrDefault()
                        : "",
                };

            // --------------------------------------------------------
            // Apply dynamic filters
            // --------------------------------------------------------
            query = query.AsQueryable().ApplyFilters(filter.Filter);

            // --------------------------------------------------------
            // Search
            // --------------------------------------------------------
            if (!string.IsNullOrWhiteSpace(filter.searchTerm))
            {
                var search = filter.searchTerm.Trim();

                query = query.Where(x =>
                    EF.Functions.Like(EF.Property<string>(x, "SampleNo") ?? "", $"%{search}%") ||
                    EF.Functions.Like(EF.Property<string>(x, "CaseNo") ?? "", $"%{search}%") ||
                    EF.Functions.Like(EF.Property<string>(x, "Customer") ?? "", $"%{search}%") ||
                    EF.Functions.Like(EF.Property<string>(x, "SubGroup") ?? "", $"%{search}%")
                );
            }

            // --------------------------------------------------------
            // Sorting
            // --------------------------------------------------------
            if (!string.IsNullOrWhiteSpace(filter.SortByColumn))
            {
                string order = filter.SortOrder == "asc" ? "ascending" : "descending";
                query = query.OrderBy($"{filter.SortByColumn} {order}");
            }

            // --------------------------------------------------------
            // Pagination
            // --------------------------------------------------------
            int totalRecords = await query.CountAsync();

            var items = await query
                .Skip((filter.PageNumber - 1) * filter.PageSize)
                .Take(filter.PageSize)
                .ToListAsync<object>();

            return new PagedResponse<object>(
                items,
                totalRecords,
                filter.PageNumber,
                filter.PageSize
            );
        }

        public async Task<object?> GetLongTermDetail(long longTermTestId)
        {
            var companyCode = loggedInUser.CompanyCode;

            // Load Long-Term Test + Header + Sample + Inward + LaboratoryTest
            var lt = await _db.LongTermTests
                .Include(x => x.TestResultHeader)
                    .ThenInclude(h => h.Parameters)
                .Include(x => x.Sample)
                .Include(x => x.Records)
                .FirstOrDefaultAsync(x =>
                    x.ID == longTermTestId &&
                    x.IsActive
                );

            if (lt == null) return null;

            // Fetch sample, test name, customer etc.
            var sample = await _db.SampleDetails
                .Include(s => s.SampleInward)
                    .ThenInclude(i => i.Customer)
                .FirstOrDefaultAsync(s => s.ID == lt.SampleID);

            var labTest = await _db.LaboratoryTests
                .FirstOrDefaultAsync(l => l.ID == lt.TestResultHeader.LaboratoryTestID);

            // Build parameter dropdown list (for recording new readings)
            var parameterList = lt.TestResultHeader.Parameters
                .Select(p => new
                {
                    p.ParameterID,
                    p.ParameterName,
                    p.Unit
                }).ToList();

            // Readings list
            var readings = lt.Records
                .OrderByDescending(r => r.RecordedAt)
                .Select(r => new
                {
                    r.ID,
                    r.RecordedAt,
                    r.DataJson,
                    Parsed = SafeParseLongTermJson(r.DataJson)
                }).ToList();

            // Final payload for UI
            var result = new
            {
                longTermTestId = lt.ID,
                sampleId = lt.SampleID,
                sampleNo = sample?.SampleNo,
                caseNo = sample?.SampleInward?.CaseNo,
                customer = sample?.SampleInward?.Customer?.Name,
                material = sample?.MetalClassificationID != null
                    ? _db.MetalClassificationMasters
                        .Where(m => m.ID == sample.MetalClassificationID)
                        .Select(m => m.Name)
                        .FirstOrDefault()
                    : null,

                testName = labTest?.Name,

                durationHours = lt.DurationHours,
                startedAt = lt.StartedAt,
                endedAt = lt.EndedAt,
                status = lt.Status,

                parameters = parameterList,
                readings
            };

            return result;
        }

        private object SafeParseLongTermJson(string json)
        {
            try
            {
                return System.Text.Json.JsonSerializer.Deserialize<object>(json);
            }
            catch
            {
                return new { error = "Invalid JSON", raw = json };
            }
        }

        public async Task<object?> GetParametersForHeader(long headerId)
        {
            var header = await _db.TestResultHeaders
                .Include(h => h.Parameters)
                .FirstOrDefaultAsync(h => h.ID == headerId);

            if (header == null)
                return null;

            var parameters = header.Parameters.OrderBy(p => p.ID).Select(p => new
            {
                p.ParameterID,
                parameterName = p.ParameterName,
                name = p.ParameterName,
                unit = p.Unit,
                value = p.Value,
                resultValue = p.Value,
                specification = (p.SpecMinValue ?? p.MinValue) != null && (p.SpecMaxValue ?? p.MaxValue) != null
                    ? $"{p.SpecMinValue ?? p.MinValue} - {p.SpecMaxValue ?? p.MaxValue}"
                    : (p.SpecMinValue ?? p.MinValue) != null ? $"Min: {p.SpecMinValue ?? p.MinValue}"
                    : (p.SpecMaxValue ?? p.MaxValue) != null ? $"Max: {p.SpecMaxValue ?? p.MaxValue}"
                    : "-",
                requirement = p.AcceptanceCriteria,
                passFail = p.ResultStatus,
                result = p.ResultStatus,
                p.IsWithinLimit,
                p.IsBillable,
                p.IsWithinNablScope,
                p.NablScopeStatus,
                p.Remarks,
                p.DecimalPrecision,
                p.ConversionFactor,
                p.ConvertedValue,
                specimenIndex = p.SpecimenIndex
            }).ToList();

            return parameters;
        }

        public async Task RecordLongTermReading(LongTermRecordDto dto)
        {
            if (dto.LongTermTestId <= 0)
                throw new Exception("Invalid long-term test ID.");

            var lt = await _db.LongTermTests
                .FirstOrDefaultAsync(x => x.ID == dto.LongTermTestId && x.IsActive);

            if (lt == null)
                throw new Exception("Long-term test not found.");

            // Convert to DataJson automatically
            var jsonObj = new
            {
                ParameterId = dto.ParameterId,
                ParameterName = (await _db.ParameterMasters.FindAsync(dto.ParameterId))?.Name,
                Value = dto.Value,
                Remarks = dto.Remarks,
                RecordedAt = DateTime.UtcNow
            };

            var record = new LongTermRecord
            {
                LongTermTestID = dto.LongTermTestId,
                DataJson = System.Text.Json.JsonSerializer.Serialize(jsonObj),
                RecordedAt = DateTime.UtcNow,
                CreatedOn = DateTime.UtcNow,
                CreatedBy = loggedInUser.EmployeeID,
                IsActive = true
            };

            _db.LongTermRecords.Add(record);
            await _db.SaveChangesAsync();
        }
        public async Task CompleteLongTermTest(long longTermTestId)
        {
            var lt = await _db.LongTermTests
                .Include(x => x.TestResultHeader)
                .FirstOrDefaultAsync(x => x.ID == longTermTestId && x.IsActive)
                ?? throw new KeyNotFoundException("Long-term test not found.");

            if (lt.Status == "Completed" || lt.Status == "Force Completed")
                throw new InvalidOperationException("Long-term test is already completed.");

            lt.Status = "Completed";
            lt.EndedAt = DateTime.UtcNow;
            await _db.SaveChangesAsync();

            // Complete the parent test header if needed
            if (lt.TestResultHeader != null && (lt.TestResultHeader.Status == "Started" || lt.TestResultHeader.Status == "Long-Term" || lt.TestResultHeader.Status == "In-Progress"))
            {
                await CompleteTest(lt.TestResultHeaderID);
            }
        }

        public async Task<string> UploadTestImageAsync(long headerId, IFormFile file, string? caption)
        {
            var header = await _db.TestResultHeaders
                .Include(h => h.Images)
                .FirstOrDefaultAsync(h => h.ID == headerId);

            if (header == null)
                throw new Exception("TestResultHeader not found");

            // Create image entry
            var resultImage = new TestResultImage
            {
                TestResultHeaderID = headerId,
                FilePath = "",
                Caption = caption,
                SortOrder = header.Images.Any() ? header.Images.Max(x => x.SortOrder) + 1 : 1
            };
            var imagePath = string.Empty;
            if (file != null)
            {
                var fileUploadResponse = await _fileUploadService.UploadFileAsync(file, FileType.Test, null, "Test-Results");
                if (fileUploadResponse == null)
                    throw new InvalidOperationException("File upload failed!");
                resultImage.FilePath = fileUploadResponse.FilePath;
                resultImage.FileName = fileUploadResponse.OriginalFileName;
                resultImage.UploadReferenceID = fileUploadResponse.ID;
                imagePath = fileUploadResponse.FilePath;
            }




            _db.TestResultImages.Add(resultImage);
            await _db.SaveChangesAsync();

            return imagePath;
        }

        public async Task<List<TestResultImageDto>> UploadTestImagesAsync(long headerId, List<IFormFile> files, List<string>? captions)
        {
            var header = await _db.TestResultHeaders
                .Include(h => h.Images)
                .FirstOrDefaultAsync(h => h.ID == headerId);

            if (header == null)
                throw new Exception("TestResultHeader not found");

            if (files == null || !files.Any())
                throw new Exception("No files provided");

            int sortOrder = header.Images.Any()
                ? header.Images.Max(x => x.SortOrder) + 1
                : 1;

            var uploadedImages = new List<TestResultImageDto>();

            for (int i = 0; i < files.Count; i++)
            {
                var file = files[i];
                var caption = captions != null && captions.Count > i
                    ? captions[i]
                    : null;

                var uploadResponse = await _fileUploadService.UploadFileAsync(
                    file,
                    FileType.Test,
                    null,
                    "Test-Results"
                );

                if (uploadResponse == null)
                    throw new InvalidOperationException("File upload failed!");

                var imageEntity = new TestResultImage
                {
                    TestResultHeaderID = headerId,
                    FilePath = uploadResponse.FilePath,
                    FileName = uploadResponse.OriginalFileName,
                    UploadReferenceID = uploadResponse.ID,
                    Caption = caption,
                    SortOrder = sortOrder++,
                    CreatedBy = loggedInUser.EmployeeID,
                    CreatedOn = DateTime.UtcNow
                };

                _db.TestResultImages.Add(imageEntity);

                uploadedImages.Add(new TestResultImageDto
                {
                    Id = imageEntity.ID,
                    FilePath = imageEntity.FilePath,
                    FileName = imageEntity.FileName,
                    Caption = caption
                });
            }

            await _db.SaveChangesAsync();
            return uploadedImages;
        }

        public async Task<List<TestResultImageDto>> UploadedTestImages(long headerId)
        {
            var header = await _db.TestResultHeaders
                 .Include(h => h.Images)
                 .FirstOrDefaultAsync(h => h.ID == headerId);
            if (header == null)
                throw new Exception("TestResultHeader not found");

            var images = header.Images.Select(x =>
            new TestResultImageDto
            {
                Id = x.ID,
                FileName = x.FileName,
                FilePath = x.FilePath,
                Caption = x.Caption
            }).ToList();

            return images;
        }

        // =====================================================================
        //  CALCULATE PARAMETERS (Trigger recalculation for all derived params)
        // =====================================================================
        public async Task<CalculateParametersResultDto> CalculateParameters(long headerId)
        {
            var header = await _db.TestResultHeaders
                .Include(h => h.Parameters)
                .FirstOrDefaultAsync(h => h.ID == headerId);

            if (header == null)
                throw new Exception("TestResultHeader not found.");

            // Build dictionary for formula vars
            var vars = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            foreach (var x in header.Parameters.Where(x => x.Value.HasValue && x.Value > 0))
            {
                vars[$"P{x.ParameterID}"] = (double)x.Value.Value;
            }

            bool changed = true;
            int loopGuard = 0;
            int recalcCount = 0;

            while (changed && loopGuard < 10)
            {
                changed = false;
                loopGuard++;

                foreach (var param in header.Parameters)
                {
                    // Use FormulaExpression first, fallback to Formula
                    string formulaToUse = !string.IsNullOrWhiteSpace(param.FormulaExpression)
                        ? param.FormulaExpression
                        : param.Formula;

                    if (!string.IsNullOrWhiteSpace(formulaToUse))
                    {
                        try
                        {
                            double? result = _formulaEvaluator.Evaluate(formulaToUse, vars);

                            if (result.HasValue)
                            {
                                decimal newValue = Math.Round((decimal)result.Value, 4);

                                if (param.Value != newValue)
                                {
                                    param.Value = newValue;
                                    param.IsCalculated = true;
                                    changed = true;
                                    recalcCount++;

                                    vars[$"P{param.ParameterID}"] = (double)newValue;
                                }
                            }
                        }
                        catch
                        {
                            param.IsCalculated = false;
                        }
                    }

                    // Determine ResultStatus using enhanced spec limits
                    decimal? specMin = param.SpecMinValue ?? param.MinValue;
                    decimal? specMax = param.SpecMaxValue ?? param.MaxValue;

                    string resultStatus = _formulaEvaluator.DetermineResultStatus(param.Value, specMin, specMax);
                    if (resultStatus != null)
                    {
                        param.ResultStatus = resultStatus;
                        param.IsWithinLimit = resultStatus != "Fail";
                    }
                    else if (param.MinValue != null || param.MaxValue != null)
                    {
                        // Fallback to existing min/max check
                        if (param.Value != null)
                        {
                            bool withinMin = param.MinValue == null || param.Value >= param.MinValue;
                            bool withinMax = param.MaxValue == null || param.Value <= param.MaxValue;
                            param.IsWithinLimit = withinMin && withinMax;
                            param.ResultStatus = param.IsWithinLimit == true ? "Pass" : "Fail";
                        }
                        else
                        {
                            param.IsWithinLimit = null;
                            param.ResultStatus = null;
                        }
                    }
                }
            }

            // MOU Guard Band — same logic as RecalculateAllParameters
            var decisionRule2 = await _db.SampleDetails
                .Where(s => s.ID == header.SampleID)
                .Join(_db.SampleInwards, s => s.InwardID, i => i.ID, (s, i) => i.DecisionRule)
                .FirstOrDefaultAsync();

            if (decisionRule2 == "With MOU consideration")
            {
                foreach (var param in header.Parameters)
                {
                    if (param.ExpandedUncertainty.HasValue && param.Value.HasValue)
                    {
                        decimal u = param.ExpandedUncertainty.Value;
                        decimal? specMin = param.SpecMinValue ?? param.MinValue;
                        decimal? specMax = param.SpecMaxValue ?? param.MaxValue;

                        if (specMin.HasValue && specMax.HasValue)
                        {
                            bool withinMin = param.Value.Value >= (specMin.Value + u);
                            bool withinMax = param.Value.Value <= (specMax.Value - u);
                            param.IsWithinLimit = withinMin && withinMax;
                            param.ResultStatus = param.IsWithinLimit == true ? "Pass" : "Fail";
                        }
                    }
                }
            }

            // Overall Pass/Fail
            header.IsOverallPass = EvaluateOverallPass(header);

            await _db.SaveChangesAsync();

            var paramResults = header.Parameters.Select(p => new ParameterCalculationResultDto
            {
                Id = p.ID,
                ParameterID = p.ParameterID,
                ParameterName = p.ParameterName,
                Value = p.Value,
                IsCalculated = p.IsCalculated,
                ResultStatus = p.ResultStatus,
                IsWithinLimit = p.IsWithinLimit
            }).ToList();

            return new CalculateParametersResultDto
            {
                Success = true,
                Message = $"Recalculated {recalcCount} parameter(s).",
                ParametersRecalculated = recalcCount,
                IsOverallPass = header.IsOverallPass,
                Parameters = paramResults
            };
        }

        // =====================================================================
        //  DELETE PARAMETER
        // =====================================================================
        public async Task DeleteParameter(long paramId)
        {
            var param = await _db.TestResultParameters.FindAsync(paramId);
            if (param == null) throw new KeyNotFoundException("Parameter not found.");

            var header = await _db.TestResultHeaders.FindAsync(param.TestResultHeaderID);
            var lockedStatuses = new[] { "Completed", "PendingVerification", "Verified" };
            if (header != null && lockedStatuses.Contains(header.Status))
                throw new InvalidOperationException($"Cannot delete parameter — test configuration is locked in '{header.Status}' status.");

            _db.TestResultParameters.Remove(param);
            await _db.SaveChangesAsync();
        }

        // =====================================================================
        //  ADD STANDALONE PARAMETER
        // =====================================================================
        public async Task<object> AddStandaloneParameter(long headerId, AddStandaloneParameterDto dto)
        {
            var header = await _db.TestResultHeaders
                .Include(h => h.Parameters)
                .FirstOrDefaultAsync(h => h.ID == headerId);

            if (header == null)
                throw new Exception("TestResultHeader not found.");

            if (header.Status != "Pending" && header.Status != "VerificationRejected")
                throw new InvalidOperationException($"Cannot add parameter — test configuration is locked in '{header.Status}' status.");

            var param = new TestResultParameter
            {
                TestResultHeaderID = headerId,
                ParameterID = 0, // standalone — no master parameter reference
                ParameterName = dto.ParameterName,
                Unit = dto.Unit ?? string.Empty,
                IsAdditional = true,
                IsStandalone = true,
                FormulaExpression = dto.FormulaExpression,
                SpecMinValue = dto.SpecMinValue,
                SpecMaxValue = dto.SpecMaxValue,
                AcceptanceCriteria = dto.AcceptanceCriteria
            };

            _db.TestResultParameters.Add(param);
            await _db.SaveChangesAsync();

            return new
            {
                Success = true,
                Message = "Standalone parameter added successfully.",
                ParameterId = param.ID,
                param.ParameterName,
                param.Unit
            };
        }

        // =====================================================================
        //  GET PARAMETERS FOR TEST METHOD (WITH MATCHED SPEC RANGES)
        // =====================================================================
        /// <summary>
        /// Picks the specification line whose conditions (dimensional factor + limit, heat treatment,
        /// product condition 1/2, test condition, product size, orientation) match what was selected on the
        /// header. A line that leaves a condition empty is a wildcard. The line with the most matching
        /// conditions wins; with nothing selected the first line is kept (same as before).
        /// </summary>
        /// <summary>
        /// True when every value of the segment lies inside the band. An empty bound is open; the symbols
        /// &gt; and &lt; exclude the boundary, anything else (≥, ≤, empty) includes it. Mirrors segmentWithinBand in
        /// LIMS/src/app/utility/helper/spec-condition.helper.ts.
        /// </summary>
        internal static bool SegmentWithinBand(
            string? segLowerSymbol, decimal? segLower, string? segUpperSymbol, decimal? segUpper,
            string? bandLowerSymbol, decimal? bandLower, string? bandUpperSymbol, decimal? bandUpper)
        {
            static bool StrictLower(string? s) => (s ?? "").Trim() == ">";
            static bool StrictUpper(string? s) => (s ?? "").Trim() == "<";

            if (bandLower.HasValue)
            {
                if (!segLower.HasValue || segLower.Value < bandLower.Value) return false;
                if (segLower.Value == bandLower.Value && StrictLower(bandLowerSymbol) && !StrictLower(segLowerSymbol)) return false;
            }
            if (bandUpper.HasValue)
            {
                if (!segUpper.HasValue || segUpper.Value > bandUpper.Value) return false;
                if (segUpper.Value == bandUpper.Value && StrictUpper(bandUpperSymbol) && !StrictUpper(segUpperSymbol)) return false;
            }
            return true;
        }

        private static SpecificationLine? PickMostSpecificSpecLine(IEnumerable<SpecificationLine> candidates, TestResultHeader header)
        {
            SpecificationLine? best = null;
            var bestScore = -1;
            foreach (var l in candidates)
            {
                var score = 0;
                var ok = true;

                void Check(bool lineHasValue, bool selected, bool equal)
                {
                    if (!lineHasValue) return;      // wildcard on the line
                    if (!selected) return;          // nothing selected for this condition yet
                    if (equal) score++; else ok = false;
                }

                // The header holds the chosen segment of the factor (e.g. "≥ 20 ≤ 25"); a line matches when that
                // segment lies inside the line's own band (e.g. "≥ 20 ≤ 40"). An older save holding a whole band
                // is a segment too, so equal bands still match.
                Check(l.DimensionalFactorID.HasValue, header.SpecDimensionalFactorID.HasValue,
                    l.DimensionalFactorID == header.SpecDimensionalFactorID
                    && SegmentWithinBand(
                        header.SpecDimLowerSymbol, header.SpecDimLowerValue, header.SpecDimUpperSymbol, header.SpecDimUpperValue,
                        l.LowerLimitValue, l.LowerLimitDecimalValue, l.UpperLimitValue, l.UpperLimitDecimalValue));
                Check(l.HeatTreatmentID.HasValue, header.SpecHeatTreatmentID.HasValue, l.HeatTreatmentID == header.SpecHeatTreatmentID);
                Check(l.ProductConditionID1.HasValue || l.ProductConditionID2.HasValue,
                    header.SpecProductConditionID1.HasValue || header.SpecProductConditionID2.HasValue,
                    l.ProductConditionID1 == header.SpecProductConditionID1 && l.ProductConditionID2 == header.SpecProductConditionID2);
                Check(!string.IsNullOrWhiteSpace(l.TestCondition), !string.IsNullOrWhiteSpace(header.SpecTestCondition),
                    string.Equals(l.TestCondition?.Trim(), header.SpecTestCondition?.Trim(), StringComparison.OrdinalIgnoreCase));
                Check(l.ProductSizeMasterID.HasValue, header.SpecProductSizeMasterID.HasValue, l.ProductSizeMasterID == header.SpecProductSizeMasterID);
                Check(l.SpecimenOrientationID.HasValue, header.SpecSpecimenOrientationID.HasValue, l.SpecimenOrientationID == header.SpecSpecimenOrientationID);

                if (!ok) continue;
                if (score > bestScore) { best = l; bestScore = score; }
            }
            return best;
        }

        /// <summary>
        /// Parameters whose master Input Type is Text: their result is a sentence (e.g. "Location of Fracture"), kept in
        /// Remarks, so a filled Remarks counts as the recorded value (same rule as Qualitative / Reported parameters).
        /// </summary>
        private async Task<HashSet<long>> LoadTextResultParameterIdsAsync(IEnumerable<long> parameterIds)
        {
            var ids = parameterIds.Where(i => i > 0).Distinct().ToList();
            if (ids.Count == 0) return new HashSet<long>();
            var textIds = await _db.ParameterMasters
                .Where(p => ids.Contains(p.ID) && p.InputType == "Text")
                .Select(p => p.ID)
                .ToListAsync();
            return textIds.ToHashSet();
        }

        public async Task<List<MethodParameterForHeaderDto>> GetMethodParametersForHeader(long headerId, long methodOrVersionId)
        {
            var header = await _db.TestResultHeaders
                .Include(h => h.Parameters)
                .Include(h => h.Sample)
                .FirstOrDefaultAsync(h => h.ID == headerId);

            if (header == null)
                throw new KeyNotFoundException($"Test result header with ID {headerId} not found.");

            // 1. Existing parameter IDs in this header to flag duplicates
            var existingParamIds = header.Parameters != null
                ? header.Parameters.Select(p => p.ParameterID).ToHashSet()
                : new HashSet<long>();

            // 2. Candidate Material Specification Grade IDs
            var candidateSpecGradeIds = new List<long>();
            if (header.Sample?.SpecificationGradeID.HasValue == true && header.Sample.SpecificationGradeID.Value > 0)
            {
                candidateSpecGradeIds.Add(header.Sample.SpecificationGradeID.Value);
            }
            if (header.Sample?.AssignedGradeID.HasValue == true && header.Sample.AssignedGradeID.Value > 0 && !candidateSpecGradeIds.Contains(header.Sample.AssignedGradeID.Value))
            {
                candidateSpecGradeIds.Add(header.Sample.AssignedGradeID.Value);
            }

            if (header.TestPlanID > 0)
            {
                var plan = await _db.TestPlans
                    .Include(p => p.GeneralTests)
                    .Include(p => p.ChemicalTests)
                    .FirstOrDefaultAsync(p => p.ID == header.TestPlanID);

                if (plan != null)
                {
                    var gt = plan.GeneralTests.FirstOrDefault(g => g.LaboratoryTestSubGroupID == header.LaboratoryTestID || g.Methods.Any(m => m.LaboratoryTestID == header.LaboratoryTestID));
                    if (gt != null)
                    {
                        if (gt.Specification1.HasValue && gt.Specification1.Value > 0 && !candidateSpecGradeIds.Contains(gt.Specification1.Value))
                            candidateSpecGradeIds.Insert(0, gt.Specification1.Value);
                        if (gt.Specification2.HasValue && gt.Specification2.Value > 0 && !candidateSpecGradeIds.Contains(gt.Specification2.Value))
                            candidateSpecGradeIds.Add(gt.Specification2.Value);
                    }
                    else
                    {
                        foreach (var g in plan.GeneralTests)
                        {
                            if (g.Specification1.HasValue && g.Specification1.Value > 0 && !candidateSpecGradeIds.Contains(g.Specification1.Value))
                                candidateSpecGradeIds.Add(g.Specification1.Value);
                            if (g.Specification2.HasValue && g.Specification2.Value > 0 && !candidateSpecGradeIds.Contains(g.Specification2.Value))
                                candidateSpecGradeIds.Add(g.Specification2.Value);
                        }
                    }

                    var ct = plan.ChemicalTests.FirstOrDefault(c => (c.TestTypes != null && c.TestTypes.Any(tt => tt.LaboratoryTestID == header.LaboratoryTestID)) || (c.LaboratoryTestAnalysisTypeID.HasValue && c.LaboratoryTestAnalysisTypeID.Value == header.LaboratoryTestID));
                    if (ct != null)
                    {
                        if (ct.Specification1.HasValue && ct.Specification1.Value > 0 && !candidateSpecGradeIds.Contains(ct.Specification1.Value))
                            candidateSpecGradeIds.Insert(0, ct.Specification1.Value);
                        if (ct.Specification2.HasValue && ct.Specification2.Value > 0 && !candidateSpecGradeIds.Contains(ct.Specification2.Value))
                            candidateSpecGradeIds.Add(ct.Specification2.Value);
                    }
                    else
                    {
                        foreach (var c in plan.ChemicalTests)
                        {
                            if (c.Specification1.HasValue && c.Specification1.Value > 0 && !candidateSpecGradeIds.Contains(c.Specification1.Value))
                                candidateSpecGradeIds.Add(c.Specification1.Value);
                            if (c.Specification2.HasValue && c.Specification2.Value > 0 && !candidateSpecGradeIds.Contains(c.Specification2.Value))
                                candidateSpecGradeIds.Add(c.Specification2.Value);
                        }
                    }
                }
            }

            // 3. Resolve TestMethodSpecificationVersion and its Parameters
            TestMethodSpecificationVersion? version = null;
            var directVersion = await _db.TestMethodSpecificationVersions
                .Include(v => v.Parameters).ThenInclude(p => p.Parameter).ThenInclude(pm => pm.ParameterUnit)
                .Include(v => v.Parameters).ThenInclude(p => p.ParameterUnit)
                .Include(v => v.TestMethodSpecification)
                .FirstOrDefaultAsync(v => v.ID == methodOrVersionId);

            if (directVersion != null)
            {
                version = directVersion;
            }
            else
            {
                var spec = await _db.TestMethodSpecifications
                    .Include(s => s.Versions).ThenInclude(v => v.Parameters).ThenInclude(p => p.Parameter).ThenInclude(pm => pm.ParameterUnit)
                    .Include(s => s.Versions).ThenInclude(v => v.Parameters).ThenInclude(p => p.ParameterUnit)
                    .FirstOrDefaultAsync(s => s.ID == methodOrVersionId);

                if (spec != null && spec.Versions.Any())
                {
                    version = spec.Versions.FirstOrDefault(v => v.IsDefault && v.Status == VersionStatus.Active)
                           ?? spec.Versions.FirstOrDefault(v => v.Status == VersionStatus.Active)
                           ?? spec.Versions.OrderByDescending(v => v.EffectiveDate).FirstOrDefault();
                }
            }

            if (version == null)
            {
                return new List<MethodParameterForHeaderDto>();
            }

            // 4. Preload SpecificationLines
            var specLines = new List<SpecificationLine>();
            string specName = string.Empty;
            if (candidateSpecGradeIds.Any())
            {
                specLines = await _db.SpecificationLines
                    .Include(sl => sl.ParameterUnit)
                    .Include(sl => sl.SpecificationGrade)
                    .Where(sl => sl.SpecificationGradeID.HasValue
                              && candidateSpecGradeIds.Contains(sl.SpecificationGradeID.Value)
                              && sl.ParameterID.HasValue)
                    .ToListAsync();

                var primaryGradeId = candidateSpecGradeIds.First();
                var gradeEntity = await _db.SpecificationGrades.FirstOrDefaultAsync(g => g.ID == primaryGradeId);
                if (gradeEntity != null)
                {
                    var headerEntity = await _db.SpecificationHeaders.FirstOrDefaultAsync(h => h.ID == gradeEntity.SpecificationHeaderID);
                    specName = headerEntity != null ? $"{headerEntity.Standard} {gradeEntity.Grade}".Trim() : gradeEntity.Grade;
                }
            }

            // 5. Construct MethodParameterForHeaderDto list
            var result = new List<MethodParameterForHeaderDto>();
            var orderedVersionParams = version.Parameters.OrderBy(p => p.SortOrder).ToList();

            foreach (var vp in orderedVersionParams)
            {
                var pm = vp.Parameter;
                if (pm == null) continue;

                SpecificationLine? matchedLine = null;
                foreach (var gradeId in candidateSpecGradeIds)
                {
                    matchedLine = PickMostSpecificSpecLine(specLines.Where(sl => sl.SpecificationGradeID == gradeId && sl.ParameterID == vp.ParameterID), header);
                    if (matchedLine != null) break;
                }

                if (matchedLine == null && candidateSpecGradeIds.Any())
                {
                    matchedLine = PickMostSpecificSpecLine(specLines.Where(sl => sl.ParameterID == vp.ParameterID), header);
                }

                var unit = vp.ParameterUnit?.Name
                        ?? matchedLine?.ParameterUnit?.Name
                        ?? pm.ParameterUnit?.Name
                        ?? string.Empty;

                string? rangeStr = null;
                if (matchedLine != null)
                {
                    if (matchedLine.MinValue.HasValue && matchedLine.MaxValue.HasValue)
                        rangeStr = $"{matchedLine.MinValue.Value:G29} - {matchedLine.MaxValue.Value:G29}";
                    else if (matchedLine.MinValue.HasValue)
                        rangeStr = $">= {matchedLine.MinValue.Value:G29}";
                    else if (matchedLine.MaxValue.HasValue)
                        rangeStr = $"<= {matchedLine.MaxValue.Value:G29}";
                    else if (!string.IsNullOrWhiteSpace(matchedLine.TextValue))
                        rangeStr = matchedLine.TextValue.Trim();
                    else if (!string.IsNullOrWhiteSpace(matchedLine.Notes))
                        rangeStr = matchedLine.Notes.Trim();
                }

                result.Add(new MethodParameterForHeaderDto
                {
                    ParameterID = vp.ParameterID,
                    ParameterName = pm.Name,
                    Unit = unit,
                    MinValue = matchedLine?.MinValue,
                    MaxValue = matchedLine?.MaxValue,
                    SpecMinValue = matchedLine?.MinValue,
                    SpecMaxValue = matchedLine?.MaxValue,
                    SpecRange = rangeStr,
                    AcceptanceCriteria = matchedLine?.Notes,
                    Equation = matchedLine?.Equation ?? pm.Formula,
                    IsAlreadyAdded = existingParamIds.Contains(vp.ParameterID),
                    Comment = vp.Comment,
                    SpecificationName = specName
                });
            }

            return result;
        }

        // =====================================================================
        //  ADD PARAMETER FROM ANOTHER TEST METHOD
        // =====================================================================
        public async Task<object> AddParameterFromMethod(long headerId, AddParameterFromMethodDto dto)
        {
            var header = await _db.TestResultHeaders
                .Include(h => h.Parameters)
                .Include(h => h.Sample)
                .FirstOrDefaultAsync(h => h.ID == headerId);

            if (header == null)
                throw new KeyNotFoundException("TestResultHeader not found.");

            if (header.Status != "Pending" && header.Status != "VerificationRejected")
                throw new InvalidOperationException($"Cannot add parameter — test configuration is locked in '{header.Status}' status.");

            // Load the parameter from master
            var masterParam = await _db.ParameterMasters
                .Include(p => p.ParameterUnit)
                .FirstOrDefaultAsync(p => p.ID == dto.ParameterID);

            if (masterParam == null)
                throw new KeyNotFoundException($"Parameter with ID {dto.ParameterID} not found in master.");

            // STRICT DUPLICATE CHECK: ensure parameter is not already in this header
            var existing = header.Parameters.FirstOrDefault(p => p.ParameterID == dto.ParameterID);
            if (existing != null)
                throw new InvalidOperationException($"Parameter '{masterParam.Name}' is already present in this test result.");

            long methodId = dto.TestMethodId.HasValue && dto.TestMethodId.Value > 0
                ? dto.TestMethodId.Value
                : dto.SourceTestMethodId;

            string testMethodName = string.Empty;
            if (methodId > 0)
            {
                var version = await _db.TestMethodSpecificationVersions
                    .Include(v => v.TestMethodSpecification)
                    .FirstOrDefaultAsync(v => v.ID == methodId);

                if (version != null)
                {
                    testMethodName = !string.IsNullOrWhiteSpace(version.TestMethodSpecification?.Name)
                        ? $"{version.TestMethodSpecification.Name} ({version.Version})"
                        : version.Version;
                }
                else
                {
                    var spec = await _db.TestMethodSpecifications.FirstOrDefaultAsync(s => s.ID == methodId);
                    if (spec != null) testMethodName = spec.Name;
                }
            }

            // Resolve Candidate Material Specification Grade IDs to match range
            var candidateSpecGradeIds = new List<long>();
            if (header.Sample?.SpecificationGradeID.HasValue == true && header.Sample.SpecificationGradeID.Value > 0)
                candidateSpecGradeIds.Add(header.Sample.SpecificationGradeID.Value);

            if (header.Sample?.AssignedGradeID.HasValue == true && header.Sample.AssignedGradeID.Value > 0 && !candidateSpecGradeIds.Contains(header.Sample.AssignedGradeID.Value))
                candidateSpecGradeIds.Add(header.Sample.AssignedGradeID.Value);

            if (header.TestPlanID > 0)
            {
                var plan = await _db.TestPlans
                    .Include(p => p.GeneralTests)
                    .Include(p => p.ChemicalTests)
                    .FirstOrDefaultAsync(p => p.ID == header.TestPlanID);

                if (plan != null)
                {
                    var gt = plan.GeneralTests.FirstOrDefault(g => g.LaboratoryTestSubGroupID == header.LaboratoryTestID || g.Methods.Any(m => m.LaboratoryTestID == header.LaboratoryTestID));
                    if (gt != null)
                    {
                        if (gt.Specification1.HasValue && gt.Specification1.Value > 0 && !candidateSpecGradeIds.Contains(gt.Specification1.Value))
                            candidateSpecGradeIds.Insert(0, gt.Specification1.Value);
                        if (gt.Specification2.HasValue && gt.Specification2.Value > 0 && !candidateSpecGradeIds.Contains(gt.Specification2.Value))
                            candidateSpecGradeIds.Add(gt.Specification2.Value);
                    }
                    else
                    {
                        foreach (var g in plan.GeneralTests)
                        {
                            if (g.Specification1.HasValue && g.Specification1.Value > 0 && !candidateSpecGradeIds.Contains(g.Specification1.Value))
                                candidateSpecGradeIds.Add(g.Specification1.Value);
                        }
                    }

                    var ct = plan.ChemicalTests.FirstOrDefault(c => (c.TestTypes != null && c.TestTypes.Any(tt => tt.LaboratoryTestID == header.LaboratoryTestID)) || (c.LaboratoryTestAnalysisTypeID.HasValue && c.LaboratoryTestAnalysisTypeID.Value == header.LaboratoryTestID));
                    if (ct != null)
                    {
                        if (ct.Specification1.HasValue && ct.Specification1.Value > 0 && !candidateSpecGradeIds.Contains(ct.Specification1.Value))
                            candidateSpecGradeIds.Insert(0, ct.Specification1.Value);
                        if (ct.Specification2.HasValue && ct.Specification2.Value > 0 && !candidateSpecGradeIds.Contains(ct.Specification2.Value))
                            candidateSpecGradeIds.Add(ct.Specification2.Value);
                    }
                    else
                    {
                        foreach (var c in plan.ChemicalTests)
                        {
                            if (c.Specification1.HasValue && c.Specification1.Value > 0 && !candidateSpecGradeIds.Contains(c.Specification1.Value))
                                candidateSpecGradeIds.Add(c.Specification1.Value);
                        }
                    }
                }
            }

            // Find matching SpecificationLine for this parameter
            SpecificationLine? specLine = null;
            if (candidateSpecGradeIds.Any())
            {
                foreach (var gradeId in candidateSpecGradeIds)
                {
                    var gradeLines = await _db.SpecificationLines
                        .Include(sl => sl.ParameterUnit)
                        .Where(sl => sl.SpecificationGradeID == gradeId && sl.ParameterID == dto.ParameterID)
                        .ToListAsync();
                    specLine = PickMostSpecificSpecLine(gradeLines, header);
                    if (specLine != null) break;
                }
            }

            var formulaExpr = specLine != null && !string.IsNullOrWhiteSpace(specLine.Equation)
                ? specLine.Equation.Trim()
                : masterParam.Formula;

            var isCalc = (specLine != null && !string.IsNullOrWhiteSpace(specLine.Equation))
                || masterParam.IsCalculated;

            var unit = specLine?.ParameterUnit?.Name
                ?? masterParam.ParameterUnit?.Name
                ?? string.Empty;

            var param = new TestResultParameter
            {
                TestResultHeaderID = headerId,
                ParameterID = masterParam.ID,
                ParameterName = masterParam.Name,
                Unit = unit,
                IsAdditional = true,
                IsStandalone = false,
                SourceTestMethodId = methodId > 0 ? methodId : null,
                TestMethodUsed = !string.IsNullOrWhiteSpace(testMethodName) ? testMethodName : null,
                Formula = formulaExpr,
                IsCalculated = isCalc,
                FormulaExpression = formulaExpr,
                MinValue = specLine?.MinValue,
                MaxValue = specLine?.MaxValue,
                SpecMinValue = specLine?.MinValue,
                SpecMaxValue = specLine?.MaxValue,
                AcceptanceCriteria = specLine?.Notes,
                SpecificationLineID = specLine?.ID,
                ParameterType = "Quantitative"
            };

            _db.TestResultParameters.Add(param);
            await _db.SaveChangesAsync();

            return new
            {
                Success = true,
                Message = $"Parameter '{param.ParameterName}' added from test method successfully.",
                ParameterId = param.ID,
                param.ParameterName,
                param.Unit,
                param.MinValue,
                param.MaxValue,
                SourceTestMethodId = param.SourceTestMethodId,
                param.TestMethodUsed
            };
        }

        // =====================================================================
        //  GET ENVIRONMENT AT TEST TIME
        // =====================================================================
        public async Task<EnvironmentAtTimeDto> GetEnvironmentAtTime(long headerId)
        {
            var header = await _db.TestResultHeaders
                .FirstOrDefaultAsync(h => h.ID == headerId);

            if (header == null)
                throw new Exception("TestResultHeader not found.");

            return new EnvironmentAtTimeDto
            {
                HeaderId = header.ID,
                LabRoomId = header.LabRoomId,
                RoomTemperature = header.RoomTemperature,
                RoomHumidity = header.RoomHumidity,
                EquipmentIdsJson = header.EquipmentIdsJson,
                TestStartTime = header.TestStartTime,
                TestEndTime = header.TestEndTime,
                PerformedByName = header.PerformedByName,
                PerformedById = header.PerformedById
            };
        }

        // =====================================================================
        //  Phase 5: Test Verification Workflow
        // =====================================================================

        public async Task SubmitForVerification(long headerId)
        {
            var header = await _db.TestResultHeaders.FindAsync(headerId);
            if (header == null) throw new KeyNotFoundException("Header not found.");
            if (!header.IsActive) throw new InvalidOperationException("Header is inactive.");

            if (header.Status != "Completed")
                throw new InvalidOperationException(
                    $"Test result must be in 'Completed' status to submit for verification. Current status: '{header.Status}'.");

            // Fix 3B — Guard: workflow must be configured before marking header and starting workflow
            var verificationEntityType = WorkFlowEntityTypeExtensions.GetEntityType(WorkFlowEntityType.Test_Verification);
            if (!await _workflowService.WorkflowExistsForEntityType(verificationEntityType))
                throw new InvalidOperationException(
                    "Cannot submit for verification: No 'Test Verification' workflow is configured. Contact administrator.");

            header.Status = "PendingVerification";
            await _db.SaveChangesAsync();

            // Only set sample status if ALL headers are submitted/verified
            var allSubmitted = !await _db.TestResultHeaders.AnyAsync(h =>
                h.SampleID == header.SampleID && h.IsActive &&
                h.Status != "PendingVerification" && h.Status != "Verified");

            if (allSubmitted)
            {
                await _sampleStatusService.ForceAutoStatusAsync(
                    header.SampleID,
                    SampleStatus.TESTING_UNDER_VERIFICATION,
                    loggedInUser.EmployeeID);
            }

            await _workflowService.StartWorkflow(headerId, verificationEntityType);
        }

        /// <summary>
        /// Submit ALL test results for a sample for verification at once.
        /// NABL ISO 17025 Clause 7.7: Reviewer must see complete picture — all specimens together.
        /// Validates: all headers must be in Completed status before submission.
        /// </summary>
        public async Task<object> SubmitSampleForVerification(long sampleId)
        {
            var headers = await _db.TestResultHeaders
                .Where(h => h.SampleID == sampleId && h.IsActive)
                .ToListAsync();

            if (!headers.Any())
                throw new Exception("No test results found for this sample.");

            // Check all tests are completed
            var incompleteHeaders = headers
                .Where(h => h.Status != "Completed" && h.Status != "PendingVerification" && h.Status != "Verified")
                .ToList();

            if (incompleteHeaders.Any())
            {
                var pendingCount = incompleteHeaders.Count;
                var pendingTests = new List<string>();
                foreach (var h in incompleteHeaders)
                {
                    var testName = await _db.LaboratoryTests
                        .Where(t => t.ID == h.LaboratoryTestID)
                        .Select(t => t.Name)
                        .FirstOrDefaultAsync() ?? "Unknown";

                    var hasMultiple = headers.Count(x => x.LaboratoryTestID == h.LaboratoryTestID) > 1;
                    pendingTests.Add(hasMultiple ? $"{testName} - Specimen {h.SequenceNo} ({h.Status})" : $"{testName} ({h.Status})");
                }

                throw new InvalidOperationException(
                    $"Cannot submit for verification. {pendingCount} test(s) not yet completed: {string.Join(", ", pendingTests)}");
            }

            // Fix 3B — Guard: workflow must be configured before submitting
            var verificationEntityType = WorkFlowEntityTypeExtensions.GetEntityType(WorkFlowEntityType.Test_Verification);
            if (!await _workflowService.WorkflowExistsForEntityType(verificationEntityType))
                throw new InvalidOperationException(
                    "Cannot submit for verification: No 'Test Verification' workflow is configured. Contact administrator.");

            // Skip already submitted
            var toSubmit = headers.Where(h => h.Status == "Completed").ToList();
            if (!toSubmit.Any())
            {
                return new { Success = true, Message = "All tests already submitted for verification.", SubmittedCount = 0 };
            }

            // Mark all as PendingVerification
            foreach (var h in toSubmit)
            {
                h.Status = "PendingVerification";
            }
            await _db.SaveChangesAsync();

            // Update sample status
            await _sampleStatusService.ForceAutoStatusAsync(
                sampleId,
                SampleStatus.TESTING_UNDER_VERIFICATION,
                loggedInUser.EmployeeID);

            // Start verification workflow per header
            foreach (var h in toSubmit)
            {
                await _workflowService.StartWorkflow(h.ID, verificationEntityType);
            }

            return new
            {
                Success = true,
                Message = $"{toSubmit.Count} test(s) submitted for verification.",
                SubmittedCount = toSubmit.Count
            };
        }

        /// <summary>
        /// Fix 3D — Explicit user-triggered "Submit for Report Review" after all tests are verified.
        /// </summary>
        public async Task SubmitForReportReview(long sampleId)
        {
            var sample = await _db.SampleDetails.FindAsync(sampleId)
                ?? throw new KeyNotFoundException("Sample not found.");

            if (sample.SampleStatus != SampleStatus.TESTING_VERIFIED.ToString())
                throw new InvalidOperationException(
                    "All test results must be verified before submitting for report review.");

            var reportReviewType = WorkFlowEntityTypeExtensions.GetEntityType(WorkFlowEntityType.Report_Review);
            if (!await _workflowService.WorkflowExistsForEntityType(reportReviewType))
                throw new InvalidOperationException(
                    "Cannot submit for report review: No 'Report Review' workflow is configured. Contact administrator.");

            var report = await _db.ReportHeaders
                .FirstOrDefaultAsync(r => r.SampleID == sampleId && r.IsActive);

            if (report == null)
            {
                var anyHeader = await _db.TestResultHeaders
                    .FirstOrDefaultAsync(h => h.SampleID == sampleId && h.IsActive);

                report = new ReportHeader
                {
                    SampleID = sampleId,
                    CertificateNo = anyHeader?.CertificateNo,
                    Status = "Pending",
                    CreatedOn = DateTime.UtcNow,
                    CreatedBy = loggedInUser.EmployeeID,
                    IsActive = true
                };

                _db.ReportHeaders.Add(report);
                await _db.SaveChangesAsync();
            }

            if (report.Status != "Pending")
                throw new InvalidOperationException($"Report is already in '{report.Status}' state.");

            report.Status = "Under Review";
            await _db.SaveChangesAsync();

            await _sampleStatusService.ForceAutoStatusAsync(
                sampleId,
                SampleStatus.REPORT_UNDER_REVIEW,
                loggedInUser.EmployeeID);

            await _workflowService.StartWorkflow(report.ID, reportReviewType);
        }

        public async Task<PagedResponse<object>> GetVerificationList(PageFilter filter)
        {
            var userId = loggedInUser.EmployeeID;
            var verificationEntityType = WorkFlowEntityTypeExtensions.GetEntityType(WorkFlowEntityType.Test_Verification);

            // Base query: show PendingVerification + recently Verified
            var query = from h in _db.TestResultHeaders
                        where h.IsActive && (h.Status == "PendingVerification" || h.Status == "Verified" || h.Status == "VerificationRejected")
                        join sample in _db.SampleDetails on h.SampleID equals sample.ID
                        join inward in _db.SampleInwards on sample.InwardID equals inward.ID
                        where inward.CompanyCode == loggedInUser.CompanyCode

                        // LEFT JOIN to workflow instance
                        join wi in _db.Set<WorkflowInstance>()
                            on new { EntityID = h.ID, EntityType = verificationEntityType, IsActive = true }
                            equals new { wi.EntityID, wi.EntityType, wi.IsActive }
                            into wiJoin
                        from wi in wiJoin.DefaultIfEmpty()

                        select new
                        {
                            h.ID,
                            SampleId = sample.ID,
                            sample.SampleNo,
                            InwardId = inward.ID,
                            inward.CaseNo,
                            TestName = _db.LaboratoryTestSubGroups
                                .Where(sg => sg.ID == h.LaboratoryTestID)
                                .Select(sg => sg.ReportTestName ?? sg.Name)
                                .FirstOrDefault()
                                ?? _db.LaboratoryTestAnalysisTypes
                                .Where(at => at.ID == h.LaboratoryTestID)
                                .Select(at => at.Name)
                                .FirstOrDefault()
                                ?? _db.LaboratoryTests
                                .Where(t => t.ID == h.LaboratoryTestID)
                                .Select(t => t.Name)
                                .FirstOrDefault(),
                            h.SequenceNo,
                            ParametersCount = h.Parameters.Count,
                            h.IsOverallPass,
                            h.IsNabl,
                            PerformedBy = h.PerformedByName,
                            h.CompletedAt,
                            h.Status,

                            // Workflow info
                            WorkflowInstanceId = wi != null ? (long?)wi.ID : null,
                            WorkflowStatus = wi != null ? wi.Status : "No Workflow",
                            CurrentStepId = wi != null ? (long?)wi.CurrentStepID : null,
                        };

            // Filters
            query = query.ApplyFilters(filter.Filter);

            // Search
            if (!string.IsNullOrWhiteSpace(filter.searchTerm))
            {
                var search = filter.searchTerm.Trim();
                query = query.Where(x =>
                    (x.SampleNo != null && x.SampleNo.Contains(search)) ||
                    (x.CaseNo != null && x.CaseNo.Contains(search)) ||
                    (x.TestName != null && x.TestName.Contains(search)) ||
                    (x.PerformedBy != null && x.PerformedBy.Contains(search)) ||
                    (x.Status != null && x.Status.Contains(search)));
            }

            int totalRecords = await query.CountAsync();

            // Sort
            var sortedQuery = !string.IsNullOrWhiteSpace(filter.SortByColumn)
                ? query.OrderBy($"{filter.SortByColumn} {(filter.SortOrder == "asc" ? "ascending" : "descending")}")
                : query.OrderByDescending(x => x.CompletedAt);

            var rawData = await sortedQuery
                .Skip((filter.PageNumber - 1) * filter.PageSize)
                .Take(filter.PageSize)
                .ToListAsync();

            // Post-process: resolve workflow step + actions
            var data = new List<object>();
            foreach (var item in rawData)
            {
                string? currentStep = null;
                bool canTakeAction = false;
                List<object>? actions = null;

                if (item.CurrentStepId.HasValue)
                {
                    var step = await _db.Set<WorkflowStep>()
                        .Include(s => s.Transitions.Where(t => t.IsActive))
                        .FirstOrDefaultAsync(s => s.ID == item.CurrentStepId.Value);

                    if (step != null)
                    {
                        currentStep = step.Name;
                        canTakeAction = Helpers.FilterHelper.IsUserApprover(step.AssignedToValue, userId);

                        if (canTakeAction)
                        {
                            actions = step.Transitions
                                .Select(t => (object)new
                                {
                                    id = item.WorkflowInstanceId,
                                    name = t.Alias ?? t.Action,
                                    action = t.Action
                                })
                                .ToList();
                        }
                    }
                }

                // Specimen label
                var specimenCount = rawData.Count(r => r.SampleId == item.SampleId
                    && r.TestName == item.TestName);
                var testLabel = specimenCount > 1
                    ? $"{item.TestName} - Specimen {item.SequenceNo}"
                    : item.TestName;

                data.Add(new
                {
                    item.ID,
                    headerId = item.ID,
                    item.SampleId,
                    item.SampleNo,
                    item.InwardId,
                    item.CaseNo,
                    testName = testLabel,
                    item.ParametersCount,
                    item.IsOverallPass,
                    item.IsNabl,
                    performedBy = item.PerformedBy,
                    completedDate = item.CompletedAt,
                    item.Status,
                    workflowInstanceId = item.WorkflowInstanceId,
                    workflowStatus = item.WorkflowStatus,
                    currentStep = currentStep,
                    canTakeAction = canTakeAction,
                    actions = actions
                });
            }

            return new PagedResponse<object>(
                data,
                totalRecords,
                filter.PageNumber,
                filter.PageSize);
        }

        public async Task VerifyTest(long headerId, string? comments)
        {
            var header = await _db.TestResultHeaders.FindAsync(headerId);
            if (header == null) throw new KeyNotFoundException("Header not found.");

            if (header.Status != "PendingVerification")
                throw new InvalidOperationException($"Cannot verify test in '{header.Status}' status. Only 'PendingVerification' tests can be verified.");

            // Try workflow-based verification first
            var instance = await _workflowService.GetActiveInstanceForEntityAsync(headerId, WorkFlowEntityTypeExtensions.GetEntityType(WorkFlowEntityType.Test_Verification));
            if (instance != null)
            {
                // Route through workflow → ApplyEntityStatusUpdate → HandleTestVerification
                await _workflowService.PerformAction(instance.ID, "Next", loggedInUser.EmployeeID, comments ?? "Verified");
                return;
            }

            // Fallback: direct status change (no workflow configured)
            header.Status = "Verified";
            header.ModifiedBy = loggedInUser.EmployeeID;
            header.ModifiedOn = DateTime.UtcNow;
            await _db.SaveChangesAsync();

            bool allVerified = !await _db.TestResultHeaders.AnyAsync(h =>
                h.SampleID == header.SampleID && h.IsActive && h.Status != "Verified");

            if (allVerified)
            {
                await _sampleStatusService.ForceAutoStatusAsync(
                    header.SampleID, SampleStatus.TESTING_VERIFIED, loggedInUser.EmployeeID);

                // ── Config-Driven Report Auto-Generation (guarded by toggle) ──
                try
                {
                    var useConfigDriven = await _db.Configurations
                        .AnyAsync(c => c.KeyName == "USE_CONFIG_DRIVEN_REPORTING" && c.Value == "true" && c.IsActive);
                    if (useConfigDriven)
                    {
                        await _reportAutoGenService.GenerateAsync(header.SampleID);
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Config-driven report auto-gen failed for sample {SampleId}", header.SampleID);
                    // Swallow — report failure must not block test verification
                }
            }
        }

        public async Task RejectVerification(long headerId, string? comments)
        {
            var header = await _db.TestResultHeaders.FindAsync(headerId);
            if (header == null) throw new KeyNotFoundException("Header not found.");

            if (header.Status != "PendingVerification")
                throw new InvalidOperationException($"Cannot reject test in '{header.Status}' status. Only 'PendingVerification' tests can be rejected.");

            // Try workflow-based rejection first
            var instance = await _workflowService.GetActiveInstanceForEntityAsync(headerId, WorkFlowEntityTypeExtensions.GetEntityType(WorkFlowEntityType.Test_Verification));
            if (instance != null)
            {
                await _workflowService.PerformAction(instance.ID, "Cancel", loggedInUser.EmployeeID, comments ?? "Rejected");
                return;
            }

            // Fallback: direct status change
            header.Status = "VerificationRejected";
            header.ModifiedBy = loggedInUser.EmployeeID;
            header.ModifiedOn = DateTime.UtcNow;
            await _db.SaveChangesAsync();

            await _sampleStatusService.ForceAutoStatusAsync(
                header.SampleID, SampleStatus.TESTING_VERIFICATION_REJECTED, loggedInUser.EmployeeID);
        }

        // =====================================================================
        //  Phase 5: Preparation Status
        // =====================================================================

        public async Task<PreparationStatusDto> GetPreparationStatus(long sampleId)
        {
            var sample = await _db.SampleDetails
                .Include(s => s.TestPlans)
                    .ThenInclude(tp => tp.GeneralTests)
                        .ThenInclude(gt => gt.Methods)
                .Include(s => s.TestPlans)
                    .ThenInclude(tp => tp.ChemicalTests)
                        .ThenInclude(ct => ct.Methods)
                .FirstOrDefaultAsync(s => s.ID == sampleId);
            if (sample == null) throw new Exception("Sample not found.");

            var result = new PreparationStatusDto
            {
                PreparationRequired = sample.TestPlans.Any(tp =>
                    tp.GeneralTests.Any(gt => gt.Methods.Any(m => !m.Cancel && m.PreparationRequired)) ||
                    tp.ChemicalTests.Any(ct => ct.Methods.Any(m => !m.Cancel && m.PreparationRequired))),
            };

            // Machining charges from MachiningChargeItems
            var machiningItems = await _db.MachiningChargeItems
                .Where(m => m.SampleID == sampleId && m.IsActive)
                .ToListAsync();
            result.MachiningCharges = machiningItems.Sum(m => m.Amount);
            result.MachiningBreakdown = machiningItems.Select(m => new MachiningChargeLineDto
            {
                Id = m.ID, Description = m.Description, Amount = m.Amount, Remark = m.Remark
            }).ToList();

            // Check if cutting charge data exists
            var cuttingHeader = await _db.CuttingChargeHeaders
                .Include(h => h.Samples)
                    .ThenInclude(s => s.CuttingChargeDetails)
                .FirstOrDefaultAsync(h => h.InwardID == sample.InwardID && h.IsActive);

            if (cuttingHeader != null)
            {
                var cuttingSample = cuttingHeader.Samples.FirstOrDefault(s => s.SampleID == sampleId);
                if (cuttingSample != null)
                {
                    result.PreparationRecorded = true;
                    result.PreparationStatus = cuttingSample.PreparationStatus;
                    result.CuttingCharges = cuttingSample.SampleTotal;
                    result.CuttingEditUrl = $"/sample/cutting/edit/{cuttingHeader.ID}";

                    result.Specimens = cuttingSample.CuttingChargeDetails.Select(d => (object)new
                    {
                        d.ID,
                        cuttingSample.SpecimenTypeId,
                        cuttingSample.Length,
                        cuttingSample.Width,
                        cuttingSample.Thickness,
                        cuttingSample.Diameter,
                        cuttingSample.Orientation
                    }).ToList();
                }
            }

            return result;
        }

        // =====================================================================
        //  Phase 6: Unified Price Summary
        // =====================================================================

        public async Task<UnifiedPriceSummaryDto> GetUnifiedPriceSummary(long sampleId)
        {
            var sample = await _db.SampleDetails
                .Include(s => s.SampleInward)
                .FirstOrDefaultAsync(s => s.ID == sampleId);

            if (sample == null) throw new Exception("Sample not found.");

            // Machining line items (fallback to legacy single amount)
            var machiningItems = await _db.MachiningChargeItems
                .Where(m => m.SampleID == sampleId && m.IsActive)
                .ToListAsync();

            var dto = new UnifiedPriceSummaryDto
            {
                SampleId = sampleId,
                InwardId = sample.InwardID,
                MachiningCharges = machiningItems.Sum(m => m.Amount),
                OtherPreparationCharges = 0,
                BillingStatus = sample.SampleInward?.BillingStatus,
                MachiningBreakdown = machiningItems.Select(m => new MachiningChargeLineDto
                {
                    Id = m.ID,
                    Description = m.Description,
                    Amount = m.Amount,
                    Remark = m.Remark
                }).ToList()
            };

            // Cutting charges
            var cuttingHeader = await _db.CuttingChargeHeaders
                .Include(h => h.Samples)
                    .ThenInclude(s => s.CuttingChargeDetails)
                .FirstOrDefaultAsync(h => h.InwardID == sample.InwardID && h.IsActive);

            if (cuttingHeader != null)
            {
                var cuttingSample = cuttingHeader.Samples.FirstOrDefault(s => s.SampleID == sampleId);
                if (cuttingSample != null)
                {
                    dto.CuttingCharges = cuttingSample.SampleTotal;
                    dto.CuttingBreakdown = cuttingSample.CuttingChargeDetails.Select(d => new CuttingChargeLineDto
                    {
                        CuttingType = d.CuttingType ?? "",
                        UnitType = d.UnitType ?? "",
                        Rate = d.Rate,
                        Quantity = d.Quantity,
                        Total = d.Total
                    }).ToList();
                }
            }

            dto.TotalPreparationCharges = dto.CuttingCharges + dto.MachiningCharges + dto.OtherPreparationCharges;

            // Test charges
            var headers = await _db.TestResultHeaders
                .Where(h => h.SampleID == sampleId && h.IsActive)
                .OrderBy(h => h.LaboratoryTestID).ThenBy(h => h.SequenceNo)
                .ToListAsync();

            // Detect multi-specimen tests for labeling
            var labTestCounts = headers.GroupBy(h => h.LaboratoryTestID)
                .ToDictionary(g => g.Key, g => g.Count());

            foreach (var h in headers)
            {
                var baseName = await _db.LaboratoryTests
                    .Where(t => t.ID == h.LaboratoryTestID)
                    .Select(t => t.Name)
                    .FirstOrDefaultAsync() ?? "Unknown";

                // Add specimen label when multiple headers share same test
                var testName = labTestCounts.GetValueOrDefault(h.LaboratoryTestID, 1) > 1
                    ? $"{baseName} - Specimen {h.SequenceNo}"
                    : baseName;

                var finalPrice = h.PriceOverridden ? (h.OverridePrice ?? 0) : (h.CalculatedPrice ?? 0);

                dto.TestCharges.Add(new TestChargeLineDto
                {
                    HeaderId = h.ID,
                    TestName = testName,
                    CalculatedPrice = h.CalculatedPrice ?? 0,
                    OverridePrice = h.OverridePrice,
                    FinalPrice = finalPrice,
                    IsOverridden = h.PriceOverridden
                });
            }

            dto.TotalTestCharges = dto.TestCharges.Sum(t => t.FinalPrice);
            dto.GrandTotal = dto.TotalPreparationCharges + dto.TotalTestCharges;

            return dto;
        }

        // =============================================================
        // Machining Charge Items — simple line items per sample
        // =============================================================

        public async Task<List<MachiningChargeLineDto>> GetMachiningItems(long sampleId)
        {
            return await _db.MachiningChargeItems
                .Where(m => m.SampleID == sampleId && m.IsActive)
                .OrderBy(m => m.ID)
                .Select(m => new MachiningChargeLineDto
                {
                    Id = m.ID,
                    Description = m.Description,
                    Amount = m.Amount,
                    Remark = m.Remark
                })
                .ToListAsync();
        }

        private async Task EnsureMachiningNotInvoicedAsync(long sampleId)
        {
            var isInvoiced = await _db.SampleDetails
                .Where(s => s.ID == sampleId)
                .Select(s => s.SampleInward!.IsInvoiceGenerated)
                .FirstOrDefaultAsync();
            if (isInvoiced)
                throw new InvalidOperationException("Machining charges cannot be modified after invoice generation.");
        }

        public async Task<MachiningChargeLineDto> AddMachiningItem(long sampleId, MachiningChargeItemDto dto)
        {
            var sample = await _db.SampleDetails.FindAsync(sampleId);
            if (sample == null) throw new Exception("Sample not found.");
            await EnsureMachiningNotInvoicedAsync(sampleId);

            var item = new MachiningChargeItem
            {
                SampleID = sampleId,
                Description = dto.Description,
                Amount = dto.Amount,
                Remark = dto.Remark,
                IsActive = true,
                CreatedOn = DateTime.UtcNow,
                CreatedBy = loggedInUser.EmployeeID,
                CompanyCode = loggedInUser.CompanyCode
            };

            _db.MachiningChargeItems.Add(item);
            await _db.SaveChangesAsync();

            return new MachiningChargeLineDto
            {
                Id = item.ID,
                Description = item.Description,
                Amount = item.Amount,
                Remark = item.Remark
            };
        }

        public async Task<MachiningChargeLineDto> UpdateMachiningItem(long itemId, MachiningChargeItemDto dto)
        {
            var item = await _db.MachiningChargeItems.FindAsync(itemId);
            if (item == null) throw new Exception("Machining charge item not found.");
            await EnsureMachiningNotInvoicedAsync(item.SampleID);

            item.Description = dto.Description;
            item.Amount = dto.Amount;
            item.Remark = dto.Remark;
            item.ModifiedOn = DateTime.UtcNow;
            item.ModifiedBy = loggedInUser.EmployeeID;

            await _db.SaveChangesAsync();

            return new MachiningChargeLineDto
            {
                Id = item.ID,
                Description = item.Description,
                Amount = item.Amount,
                Remark = item.Remark
            };
        }

        public async Task DeleteMachiningItem(long itemId)
        {
            var item = await _db.MachiningChargeItems.FindAsync(itemId);
            if (item == null) throw new Exception("Machining charge item not found.");
            await EnsureMachiningNotInvoicedAsync(item.SampleID);

            item.IsActive = false;
            item.ModifiedOn = DateTime.UtcNow;
            item.ModifiedBy = loggedInUser.EmployeeID;

            await _db.SaveChangesAsync();
        }

        // ─────────────────────────────────────────────────
        // Orientation Mismatch Check
        // ─────────────────────────────────────────────────
        public async Task<OrientationCheckResultDto> CheckOrientationMismatch(long headerId)
        {
            var result = new OrientationCheckResultDto();

            var header = await _db.TestResultHeaders
                .Include(h => h.Parameters)
                .Include(h => h.Sample)
                .FirstOrDefaultAsync(h => h.ID == headerId);

            if (header == null)
                return result;

            // Get the actual orientation from cutting records for this sample
            var cuttingSample = await _db.CuttingChargeSamples
                .Where(c => c.SampleID == header.SampleID)
                .OrderByDescending(c => c.ID)
                .FirstOrDefaultAsync();

            var actualOrientation = cuttingSample?.Orientation;

            // If no cutting data exists, no orientation to validate against
            if (string.IsNullOrWhiteSpace(actualOrientation))
                return result;

            // Check each parameter that has a specification line with a mandated orientation
            var paramsWithSpecLine = header.Parameters
                .Where(p => p.SpecificationLineID.HasValue)
                .ToList();

            if (!paramsWithSpecLine.Any())
                return result;

            var specLineIds = paramsWithSpecLine
                .Select(p => p.SpecificationLineID!.Value)
                .Distinct()
                .ToList();

            var specLines = await _db.Set<SpecificationLine>()
                .Where(sl => specLineIds.Contains(sl.ID) && sl.SpecimenOrientationID.HasValue)
                .Include(sl => sl.SpecimenOrientation)
                .ToListAsync();

            foreach (var param in paramsWithSpecLine)
            {
                var specLine = specLines.FirstOrDefault(sl => sl.ID == param.SpecificationLineID);
                if (specLine?.SpecimenOrientation == null) continue;

                var mandatedName = specLine.SpecimenOrientation.Name ?? "";
                var mandatedCode = specLine.SpecimenOrientation.Code ?? "";

                // Compare (case-insensitive) actual vs mandated orientation
                var isMatch = actualOrientation.Equals(mandatedName, StringComparison.OrdinalIgnoreCase)
                           || actualOrientation.Equals(mandatedCode, StringComparison.OrdinalIgnoreCase);

                if (!isMatch)
                {
                    result.Warnings.Add(new OrientationMismatchWarningDto
                    {
                        ParameterId = param.ParameterID,
                        ParameterName = param.ParameterName,
                        RequiredOrientation = mandatedName,
                        ActualOrientation = actualOrientation,
                        SpecificationLineId = param.SpecificationLineID
                    });
                }
            }

            result.HasMismatches = result.Warnings.Any();
            return result;
        }

        // -------------------------------------------------------------
        // Environment Recording & Lab Rooms
        // -------------------------------------------------------------
        public async Task<object> UpdateEnvironmentAsync(long headerId, UpdateEnvironmentDto dto)
        {
            var header = await _db.TestResultHeaders.FindAsync(headerId);
            if (header == null)
                throw new KeyNotFoundException($"TestResultHeader with ID {headerId} not found");

            header.RoomTemperature = dto.RoomTemperature;
            header.RoomHumidity = dto.RoomHumidity;
            header.LabRoomId = dto.LabRoomId;
            header.ModifiedOn = DateTime.UtcNow;

            await _db.SaveChangesAsync();

            string? roomName = null;
            if (header.LabRoomId.HasValue)
            {
                roomName = await _db.LabRooms
                    .Where(r => r.ID == header.LabRoomId.Value)
                    .Select(r => r.Name)
                    .FirstOrDefaultAsync();
            }

            return new
            {
                headerId = header.ID,
                roomTemperature = header.RoomTemperature,
                roomHumidity = header.RoomHumidity,
                labRoomId = header.LabRoomId,
                labRoomName = roomName
            };
        }

        public async Task<List<object>> GetLabRoomsDropdownAsync()
        {
            var list = await _db.LabRooms
                .Where(r => r.IsActive)
                .OrderBy(r => r.Name)
                .Select(r => new
                {
                    id = r.ID,
                    name = r.Name,
                    code = r.Code,
                    defaultTempMin = r.DefaultTempMin,
                    defaultTempMax = r.DefaultTempMax,
                    defaultHumidityMin = r.DefaultHumidityMin,
                    defaultHumidityMax = r.DefaultHumidityMax
                })
                .ToListAsync();

            return list.Cast<object>().ToList();
        }

        public async Task<object> GetDailyEnvironmentAsync(long? labRoomId = null)
        {
            decimal? temp = null;
            decimal? humidity = null;
            long? roomId = labRoomId;
            string? roomName = null;

            if (labRoomId.HasValue)
            {
                var roomEnv = await _db.NablEnvironmentMonitorings
                    .Where(e => e.IsActive && !e.IsObsolete && e.LabRoomId == labRoomId
                        && e.MonitoringDate != null && e.MonitoringDate.Value.Date == DateTime.UtcNow.Date)
                    .OrderByDescending(e => e.MonitoringDate)
                    .FirstOrDefaultAsync();

                if (roomEnv != null)
                {
                    temp = roomEnv.Temperature;
                    humidity = roomEnv.Humidity;
                }

                var room = await _db.LabRooms.FindAsync(labRoomId.Value);
                if (room != null)
                {
                    roomName = room.Name;
                }
            }

            if (temp == null || humidity == null)
            {
                var latestEnv = await _db.NablEnvironmentMonitorings
                    .Where(e => e.IsActive && !e.IsObsolete && e.MonitoringDate != null
                        && e.MonitoringDate.Value.Date == DateTime.UtcNow.Date)
                    .OrderByDescending(e => e.MonitoringDate)
                    .FirstOrDefaultAsync();

                if (latestEnv != null)
                {
                    temp ??= latestEnv.Temperature;
                    humidity ??= latestEnv.Humidity;
                    if (!roomId.HasValue && latestEnv.LabRoomId.HasValue)
                    {
                        roomId = latestEnv.LabRoomId;
                        var r = await _db.LabRooms.FindAsync(roomId.Value);
                        if (r != null) roomName = r.Name;
                    }
                }
            }

            // Fallback: if no monitoring today, get the most recent monitoring record
            if (temp == null || humidity == null)
            {
                var anyLatest = await _db.NablEnvironmentMonitorings
                    .Where(e => e.IsActive && !e.IsObsolete)
                    .OrderByDescending(e => e.MonitoringDate)
                    .FirstOrDefaultAsync();

                if (anyLatest != null)
                {
                    temp ??= anyLatest.Temperature;
                    humidity ??= anyLatest.Humidity;
                    if (!roomId.HasValue && anyLatest.LabRoomId.HasValue)
                    {
                        roomId = anyLatest.LabRoomId;
                        var r = await _db.LabRooms.FindAsync(roomId.Value);
                        if (r != null) roomName = r.Name;
                    }
                }
            }

            return new
            {
                roomTemperature = temp,
                roomHumidity = humidity,
                labRoomId = roomId,
                labRoomName = roomName
            };
        }

        // =====================================================================
        //  EXECUTION LAYOUT HYBRID ARCHITECTURE METHODS
        // =====================================================================

        public async Task<RetestComparisonDto> CompareRetestResultsAsync(long retestHeaderId)
        {
            var retestHeader = await _db.TestResultHeaders
                .Include(h => h.Parameters)
                .FirstOrDefaultAsync(h => h.ID == retestHeaderId);

            if (retestHeader == null || !retestHeader.RetestOfHeaderId.HasValue)
                throw new KeyNotFoundException($"Retest header {retestHeaderId} not found or has no linked original test.");

            var originalHeader = await _db.TestResultHeaders
                .Include(h => h.Parameters)
                .FirstOrDefaultAsync(h => h.ID == retestHeader.RetestOfHeaderId.Value);

            if (originalHeader == null)
                throw new KeyNotFoundException($"Original header {retestHeader.RetestOfHeaderId.Value} not found.");

            var primaryRetestParam = retestHeader.Parameters.FirstOrDefault(p => p.Value.HasValue);
            var primaryOrigParam = primaryRetestParam != null
                ? originalHeader.Parameters.FirstOrDefault(p => p.ParameterID == primaryRetestParam.ParameterID)
                : null;

            decimal? origVal = primaryOrigParam?.Value;
            decimal? retVal = primaryRetestParam?.Value;
            decimal? diff = (retVal.HasValue && origVal.HasValue) ? retVal.Value - origVal.Value : null;
            decimal? pct = (diff.HasValue && origVal.HasValue && origVal.Value != 0) ? Math.Abs(diff.Value / origVal.Value) * 100 : null;

            return new RetestComparisonDto
            {
                SpecimenCode = "S1",
                ParameterCode = primaryRetestParam?.ParameterName ?? "Primary",
                ReadingSequence = 1,
                OriginalValue = origVal,
                RetestValue = retVal,
                Difference = diff,
                PercentageDeviation = pct
            };
        }

        public async Task<object> ApprovalLockAndHashAsync(long headerId)
        {
            var header = await _db.TestResultHeaders
                .Include(h => h.Parameters)
                .FirstOrDefaultAsync(h => h.ID == headerId)
                ?? throw new KeyNotFoundException($"Header not found: {headerId}");

            var canonicalBuilder = new System.Text.StringBuilder();
            canonicalBuilder.Append($"HEADER:{header.ID}|SAMPLE:{header.SampleID}|STATUS:{header.Status}|NABL:{header.IsNabl}|PASS:{header.IsOverallPass}|");
            foreach (var p in header.Parameters.OrderBy(p => p.ParameterID))
            {
                canonicalBuilder.Append($"P:{p.ParameterID}={p.Value}:{p.Unit}:{p.IsReportable}|");
            }

            using var sha = System.Security.Cryptography.SHA256.Create();
            var hashBytes = sha.ComputeHash(System.Text.Encoding.UTF8.GetBytes(canonicalBuilder.ToString()));
            var hashString = Convert.ToHexString(hashBytes);

            header.ApprovalHash = hashString;
            header.ApprovedAt = DateTime.UtcNow;
            header.ApprovedById = loggedInUser.EmployeeID;
            header.Status = "Approved";

            await _db.SaveChangesAsync();

            await LogAuditInternalAsync(header.ID, "TestResultHeader", header.ID, "Status", "Verified", "Approved", $"Sealed with SHA-256 hash: {hashString}");

            return new { Success = true, ApprovalHash = hashString, ApprovedAt = header.ApprovedAt };
        }

        public async Task<List<TestResultAuditLogDto>> GetAuditLogsAsync(long headerId)
        {
            var logs = await _db.TestResultAuditLogs
                .Where(a => a.TestResultHeaderID == headerId)
                .OrderByDescending(a => a.ChangedOn)
                .ToListAsync();

            var userIds = logs.Select(l => l.ChangedBy).Distinct().ToList();
            var users = await _db.EmployeeMasters
                .Where(e => userIds.Contains(e.ID))
                .ToDictionaryAsync(e => e.ID, e => e.Name);

            return logs.Select(l => new TestResultAuditLogDto
            {
                Id = l.ID,
                TestResultHeaderId = l.TestResultHeaderID,
                EntityName = l.EntityName,
                EntityId = l.EntityID,
                FieldName = l.FieldName,
                OldValue = l.OldValue,
                NewValue = l.NewValue,
                ChangeReason = l.ChangeReason,
                ChangedBy = l.ChangedBy,
                ChangedByName = users.TryGetValue(l.ChangedBy, out var name) ? name : "User #" + l.ChangedBy,
                ChangedOn = l.ChangedOn
            }).ToList();
        }

        public async Task<object> PatchExecutionSectionAsync(long headerId, PatchExecutionSectionDto dto)
        {
            var header = await _db.TestResultHeaders
                .FirstOrDefaultAsync(h => h.ID == headerId)
                ?? throw new KeyNotFoundException($"Header not found: {headerId}");

            var blockedStatuses = new[] { "Approved", "Verified" };
            if (blockedStatuses.Contains(header.Status))
                throw new InvalidOperationException($"Cannot patch section — test is in '{header.Status}' status.");

            if (dto.Readings != null)
            {
                await SyncReadingsAsync(headerId, dto.Readings);
            }
            if (dto.Locations != null)
            {
                await SyncLocationsAsync(headerId, dto.Locations);
            }
            if (dto.TraversePoints != null)
            {
                await SyncTraversePointsAsync(headerId, dto.TraversePoints);
            }
            if (dto.Checklist != null)
            {
                await SyncChecklistItemsAsync(headerId, dto.Checklist);
            }
            if (dto.Observations != null)
            {
                await SyncObservationsAsync(headerId, dto.Observations);
            }
            if (!string.IsNullOrEmpty(dto.CustomSectionDataJson))
            {
                header.ExecutionExtraJson = dto.CustomSectionDataJson;
            }

            header.ModifiedBy = loggedInUser.EmployeeID;
            header.ModifiedOn = DateTime.UtcNow;

            await _db.SaveChangesAsync();

            await LogAuditInternalAsync(headerId, "TestResultHeader", headerId, "SectionPatch", dto.SectionType, "Updated", dto.ChangeReason ?? "Section patched via execution layout");

            return new { Success = true, Message = $"Section {dto.SectionType} patched successfully." };
        }

        private async Task<(List<TestResultReadingDto> readings, List<TestResultLocationDto> locations, List<TestResultTraversePointDto> traverse, List<TestResultChecklistItemDto> checklist, List<TestResultObservationDto> observations)> LoadHybridCollectionsAsync(long headerId)
        {
            var readings = await _db.TestResultReadings
                .Where(r => r.TestResultHeaderID == headerId && r.IsActive)
                .OrderBy(r => r.SequenceNo)
                .Select(r => new TestResultReadingDto
                {
                    Id = r.ID,
                    TestResultParameterId = r.TestResultParameterID,
                    ParameterCode = r.ParameterCode,
                    SpecimenCode = r.SpecimenCode,
                    LocationCode = r.LocationCode,
                    SequenceNo = r.SequenceNo,
                    Value = r.Value,
                    Unit = r.Unit,
                    IsVoided = r.IsVoided,
                    VoidReason = r.VoidReason
                }).ToListAsync();

            var locations = await _db.TestResultLocations
                .Where(l => l.TestResultHeaderID == headerId && l.IsActive)
                .OrderBy(l => l.SequenceNo)
                .Select(l => new TestResultLocationDto
                {
                    Id = l.ID,
                    LocationCode = l.LocationCode,
                    DisplayName = l.DisplayName,
                    SequenceNo = l.SequenceNo,
                    IsRuntimeAdded = l.IsRuntimeAdded,
                    AddedReason = l.AddedReason,
                    IsReportable = l.IsReportable,
                    IsVoided = l.IsVoided,
                    VoidReason = l.VoidReason
                }).ToListAsync();

            var traverse = await _db.TestResultTraversePoints
                .Where(t => t.TestResultHeaderID == headerId && t.IsActive)
                .OrderBy(t => t.SequenceNo)
                .Select(t => new TestResultTraversePointDto
                {
                    Id = t.ID,
                    SpecimenCode = t.SpecimenCode,
                    SequenceNo = t.SequenceNo,
                    Distance = t.Distance,
                    HardnessValue = t.HardnessValue,
                    HardnessUnit = t.HardnessUnit,
                    IsBelowCutoff = t.IsBelowCutoff,
                    IsVoided = t.IsVoided
                }).ToListAsync();

            var checklist = await _db.TestResultChecklistItems
                .Where(c => c.TestResultHeaderID == headerId && c.IsActive)
                .Select(c => new TestResultChecklistItemDto
                {
                    Id = c.ID,
                    ItemCode = c.ItemCode,
                    ItemDescription = c.ItemDescription,
                    Status = c.Status,
                    Remarks = c.Remarks,
                    CheckedBy = c.CheckedBy,
                    CheckedAt = c.CheckedAt,
                    IsReportable = c.IsReportable,
                    IsVoided = c.IsVoided
                }).ToListAsync();

            var observations = await _db.TestResultObservations
                .Where(o => o.TestResultHeaderID == headerId && o.IsActive)
                .Select(o => new TestResultObservationDto
                {
                    Id = o.ID,
                    ObservationCode = o.ObservationCode,
                    Category = o.Category,
                    ObservationText = o.ObservationText,
                    IsRuntimeAdded = o.IsRuntimeAdded,
                    AddedReason = o.AddedReason,
                    IsReportable = o.IsReportable,
                    IsVoided = o.IsVoided,
                    VoidReason = o.VoidReason
                }).ToListAsync();

            return (readings, locations, traverse, checklist, observations);
        }

        private async Task LogAuditInternalAsync(long headerId, string entityName, long entityId, string fieldName, string? oldVal, string? newVal, string? reason)
        {
            var log = new TestResultAuditLog
            {
                TestResultHeaderID = headerId,
                EntityName = entityName,
                EntityID = entityId,
                FieldName = fieldName,
                OldValue = oldVal,
                NewValue = newVal,
                ChangeReason = reason,
                ChangedBy = loggedInUser.EmployeeID,
                ChangedOn = DateTime.UtcNow
            };
            _db.TestResultAuditLogs.Add(log);
        }

        /// <summary>
        /// A reading is identified by parameter + specimen + location + sequence number. The client may send the id of
        /// a reading it loaded, but a reading it sends without an id (every save of the result screen) is matched to the
        /// stored one by that key, so a save does not duplicate rows and every changed value is audited.
        /// Stored readings that were not sent again are deactivated (soft delete), so emptied lists really clear.
        /// </summary>
        private async Task SyncReadingsAsync(long headerId, List<TestResultReadingDto> dtos)
        {
            var existing = await _db.TestResultReadings
                .Where(r => r.TestResultHeaderID == headerId && r.IsActive)
                .ToListAsync();

            var headerParams = await _db.TestResultParameters
                .Where(p => p.TestResultHeaderID == headerId)
                .ToListAsync();
            var validParamSet = new HashSet<long>(headerParams.Select(p => p.ID));

            static string KeyOf(string? parameterCode, string? specimenCode, string? locationCode, int sequenceNo) =>
                string.Join("|",
                    (parameterCode ?? "").Trim().ToLowerInvariant(),
                    string.IsNullOrWhiteSpace(specimenCode) ? "s1" : specimenCode.Trim().ToLowerInvariant(),
                    (locationCode ?? "").Trim().ToLowerInvariant(),
                    sequenceNo);

            var byKey = new Dictionary<string, TestResultReading>();
            foreach (var r in existing)
            {
                // the first stored row of a key is the one a save updates (older duplicates are deactivated below)
                byKey.TryAdd(KeyOf(r.ParameterCode, r.SpecimenCode, r.LocationCode, r.SequenceNo), r);
            }
            var matchedIds = new HashSet<long>();

            foreach (var dto in dtos)
            {
                long? validParamId = null;
                if (dto.TestResultParameterId.HasValue && validParamSet.Contains(dto.TestResultParameterId.Value))
                {
                    validParamId = dto.TestResultParameterId.Value;
                }
                else if (!string.IsNullOrWhiteSpace(dto.ParameterCode))
                {
                    var matched = headerParams.FirstOrDefault(p =>
                        string.Equals(p.ParameterName, dto.ParameterCode, StringComparison.OrdinalIgnoreCase));
                    if (matched != null)
                    {
                        validParamId = matched.ID;
                    }
                }

                var specimenCode = string.IsNullOrWhiteSpace(dto.SpecimenCode) ? "S1" : dto.SpecimenCode;
                TestResultReading? match = null;
                if (dto.Id > 0)
                {
                    match = existing.FirstOrDefault(r => r.ID == dto.Id && !matchedIds.Contains(r.ID));
                }
                if (match == null && byKey.TryGetValue(KeyOf(dto.ParameterCode, specimenCode, dto.LocationCode, dto.SequenceNo), out var byNaturalKey)
                    && !matchedIds.Contains(byNaturalKey.ID))
                {
                    match = byNaturalKey;
                }

                if (match != null)
                {
                    matchedIds.Add(match.ID);
                    if (match.Value != dto.Value)
                    {
                        await LogAuditInternalAsync(headerId, "TestResultReading", match.ID, "Value", match.Value?.ToString(), dto.Value?.ToString(), dto.VoidReason);
                    }
                    if (validParamId.HasValue) match.TestResultParameterID = validParamId;
                    match.ParameterCode = dto.ParameterCode;
                    match.SpecimenCode = specimenCode;
                    match.LocationCode = dto.LocationCode;
                    match.SequenceNo = dto.SequenceNo;
                    match.Value = dto.Value;
                    match.Unit = dto.Unit;
                    match.IsVoided = dto.IsVoided ?? false;
                    match.VoidReason = dto.VoidReason;
                    match.ModifiedBy = loggedInUser.EmployeeID;
                    match.ModifiedOn = DateTime.UtcNow;
                }
                else
                {
                    var newReading = new TestResultReading
                    {
                        TestResultHeaderID = headerId,
                        TestResultParameterID = validParamId,
                        ParameterCode = dto.ParameterCode,
                        SpecimenCode = specimenCode,
                        LocationCode = dto.LocationCode,
                        SequenceNo = dto.SequenceNo,
                        Value = dto.Value,
                        Unit = dto.Unit,
                        IsVoided = dto.IsVoided ?? false,
                        VoidReason = dto.VoidReason,
                        CreatedBy = loggedInUser.EmployeeID,
                        CreatedOn = DateTime.UtcNow,
                        CompanyCode = loggedInUser.CompanyCode ?? "LIMS",
                        IsActive = true
                    };
                    _db.TestResultReadings.Add(newReading);
                }
            }

            foreach (var stale in existing.Where(x => !matchedIds.Contains(x.ID)))
            {
                stale.IsActive = false;
                stale.ModifiedBy = loggedInUser.EmployeeID;
                stale.ModifiedOn = DateTime.UtcNow;
            }
        }

        /// <summary>
        /// A location is identified by its code within the header. The client may send the id of a location it loaded;
        /// one it sends without an id (a location taken from the layout) is matched to the stored one by that code, so a
        /// save does not duplicate it and the readings recorded under the code keep their location.
        /// Stored locations that were not sent again are deactivated (soft delete).
        /// </summary>
        private async Task SyncLocationsAsync(long headerId, List<TestResultLocationDto> dtos)
        {
            var existing = await _db.TestResultLocations
                .Where(l => l.TestResultHeaderID == headerId && l.IsActive)
                .ToListAsync();
            var matchedIds = new HashSet<long>();

            foreach (var dto in dtos)
            {
                TestResultLocation? match = null;
                if (dto.Id > 0)
                {
                    match = existing.FirstOrDefault(l => l.ID == dto.Id && !matchedIds.Contains(l.ID));
                }
                if (match == null && !string.IsNullOrWhiteSpace(dto.LocationCode))
                {
                    match = existing.FirstOrDefault(l => !matchedIds.Contains(l.ID)
                        && string.Equals(l.LocationCode, dto.LocationCode, StringComparison.OrdinalIgnoreCase));
                }

                if (match != null)
                {
                    matchedIds.Add(match.ID);
                    match.DisplayName = dto.DisplayName;
                    match.SequenceNo = dto.SequenceNo;
                    match.IsReportable = dto.IsReportable ?? true;
                    match.IsVoided = dto.IsVoided ?? false;
                    match.VoidReason = dto.VoidReason;
                    match.ModifiedBy = loggedInUser.EmployeeID;
                    match.ModifiedOn = DateTime.UtcNow;
                }
                else
                {
                    var newLoc = new TestResultLocation
                    {
                        TestResultHeaderID = headerId,
                        LocationCode = dto.LocationCode,
                        DisplayName = dto.DisplayName,
                        SequenceNo = dto.SequenceNo,
                        IsRuntimeAdded = dto.IsRuntimeAdded ?? false,
                        AddedReason = dto.AddedReason,
                        IsReportable = dto.IsReportable ?? true,
                        IsVoided = dto.IsVoided ?? false,
                        VoidReason = dto.VoidReason,
                        CreatedBy = loggedInUser.EmployeeID,
                        CreatedOn = DateTime.UtcNow,
                        CompanyCode = loggedInUser.CompanyCode ?? "LIMS",
                        IsActive = true
                    };
                    _db.TestResultLocations.Add(newLoc);
                }
            }

            foreach (var stale in existing.Where(x => !matchedIds.Contains(x.ID)))
            {
                stale.IsActive = false;
                stale.ModifiedBy = loggedInUser.EmployeeID;
                stale.ModifiedOn = DateTime.UtcNow;
            }
        }

        private async Task SyncTraversePointsAsync(long headerId, List<TestResultTraversePointDto> dtos)
        {
            var existing = await _db.TestResultTraversePoints
                .Where(t => t.TestResultHeaderID == headerId && t.IsActive)
                .ToListAsync();

            // Rows no longer sent by the client are deactivated (soft delete), so emptied lists really clear
            var keepIds = dtos.Where(d => d.Id > 0).Select(d => d.Id).ToHashSet();
            foreach (var stale in existing.Where(x => !keepIds.Contains(x.ID)))
            {
                stale.IsActive = false;
                stale.ModifiedBy = loggedInUser.EmployeeID;
                stale.ModifiedOn = DateTime.UtcNow;
            }

            foreach (var dto in dtos)
            {
                if (dto.Id > 0)
                {
                    var match = existing.FirstOrDefault(t => t.ID == dto.Id);
                    if (match != null)
                    {
                        match.Distance = dto.Distance;
                        match.HardnessValue = dto.HardnessValue;
                        match.HardnessUnit = dto.HardnessUnit;
                        match.IsBelowCutoff = dto.IsBelowCutoff ?? false;
                        match.IsVoided = dto.IsVoided ?? false;
                        match.ModifiedBy = loggedInUser.EmployeeID;
                        match.ModifiedOn = DateTime.UtcNow;
                    }
                }
                else
                {
                    var newPoint = new TestResultTraversePoint
                    {
                        TestResultHeaderID = headerId,
                        SpecimenCode = string.IsNullOrWhiteSpace(dto.SpecimenCode) ? "S1" : dto.SpecimenCode,
                        SequenceNo = dto.SequenceNo,
                        Distance = dto.Distance,
                        HardnessValue = dto.HardnessValue,
                        HardnessUnit = string.IsNullOrWhiteSpace(dto.HardnessUnit) ? "HV 0.5" : dto.HardnessUnit,
                        IsBelowCutoff = dto.IsBelowCutoff ?? false,
                        IsVoided = dto.IsVoided ?? false,
                        CreatedBy = loggedInUser.EmployeeID,
                        CreatedOn = DateTime.UtcNow,
                        CompanyCode = loggedInUser.CompanyCode ?? "LIMS",
                        IsActive = true
                    };
                    _db.TestResultTraversePoints.Add(newPoint);
                }
            }
        }

        private async Task SyncChecklistItemsAsync(long headerId, List<TestResultChecklistItemDto> dtos)
        {
            var existing = await _db.TestResultChecklistItems
                .Where(c => c.TestResultHeaderID == headerId && c.IsActive)
                .ToListAsync();

            // Rows no longer sent by the client are deactivated (soft delete), so emptied lists really clear
            var keepIds = dtos.Where(d => d.Id > 0).Select(d => d.Id).ToHashSet();
            foreach (var stale in existing.Where(x => !keepIds.Contains(x.ID)))
            {
                stale.IsActive = false;
                stale.ModifiedBy = loggedInUser.EmployeeID;
                stale.ModifiedOn = DateTime.UtcNow;
            }

            foreach (var dto in dtos)
            {
                if (dto.Id > 0)
                {
                    var match = existing.FirstOrDefault(c => c.ID == dto.Id);
                    if (match != null)
                    {
                        match.Status = dto.Status;
                        match.Remarks = dto.Remarks;
                        match.CheckedBy = dto.CheckedBy ?? loggedInUser.EmployeeID;
                        match.CheckedAt = DateTime.UtcNow;
                        match.IsReportable = dto.IsReportable ?? false;
                        match.IsVoided = dto.IsVoided ?? false;
                        match.ModifiedBy = loggedInUser.EmployeeID;
                        match.ModifiedOn = DateTime.UtcNow;
                    }
                }
                else
                {
                    var newItem = new TestResultChecklistItem
                    {
                        TestResultHeaderID = headerId,
                        ItemCode = dto.ItemCode,
                        ItemDescription = dto.ItemDescription,
                        Status = dto.Status,
                        Remarks = dto.Remarks,
                        CheckedBy = dto.CheckedBy ?? loggedInUser.EmployeeID,
                        CheckedAt = DateTime.UtcNow,
                        IsReportable = dto.IsReportable ?? false,
                        IsVoided = dto.IsVoided ?? false,
                        CreatedBy = loggedInUser.EmployeeID,
                        CreatedOn = DateTime.UtcNow,
                        CompanyCode = loggedInUser.CompanyCode ?? "LIMS",
                        IsActive = true
                    };
                    _db.TestResultChecklistItems.Add(newItem);
                }
            }
        }

        private async Task SyncObservationsAsync(long headerId, List<TestResultObservationDto> dtos)
        {
            var existing = await _db.TestResultObservations
                .Where(o => o.TestResultHeaderID == headerId && o.IsActive)
                .ToListAsync();

            // Rows no longer sent by the client are deactivated (soft delete), so emptied lists really clear
            var keepIds = dtos.Where(d => d.Id > 0).Select(d => d.Id).ToHashSet();
            foreach (var stale in existing.Where(x => !keepIds.Contains(x.ID)))
            {
                stale.IsActive = false;
                stale.ModifiedBy = loggedInUser.EmployeeID;
                stale.ModifiedOn = DateTime.UtcNow;
            }

            foreach (var dto in dtos)
            {
                if (dto.Id > 0)
                {
                    var match = existing.FirstOrDefault(o => o.ID == dto.Id);
                    if (match != null)
                    {
                        match.Category = dto.Category;
                        match.ObservationText = dto.ObservationText;
                        match.IsReportable = dto.IsReportable ?? true;
                        match.IsVoided = dto.IsVoided ?? false;
                        match.VoidReason = dto.VoidReason;
                        match.ModifiedBy = loggedInUser.EmployeeID;
                        match.ModifiedOn = DateTime.UtcNow;
                    }
                }
                else
                {
                    var newObs = new TestResultObservation
                    {
                        TestResultHeaderID = headerId,
                        ObservationCode = string.IsNullOrWhiteSpace(dto.ObservationCode) ? "OBS_" + Guid.NewGuid().ToString("N")[..6] : dto.ObservationCode,
                        Category = dto.Category,
                        ObservationText = dto.ObservationText,
                        IsRuntimeAdded = dto.IsRuntimeAdded ?? false,
                        AddedReason = dto.AddedReason,
                        IsReportable = dto.IsReportable ?? true,
                        IsVoided = dto.IsVoided ?? false,
                        VoidReason = dto.VoidReason,
                        CreatedBy = loggedInUser.EmployeeID,
                        CreatedOn = DateTime.UtcNow,
                        CompanyCode = loggedInUser.CompanyCode ?? "LIMS",
                        IsActive = true
                    };
                    _db.TestResultObservations.Add(newObs);
                }
            }
        }

        /// <summary>
        /// Resets all test execution results for a sample (clears parameters, readings, observations, images, extra JSON),
        /// resetting status to 'Under Testing' and re-populating clean, unentered parameters from the test plan.
        /// </summary>
        public async Task<object> ResetSampleResultsAsync(long sampleId)
        {
            var sample = await _db.SampleDetails
                .Include(s => s.TestPlans)
                .FirstOrDefaultAsync(s => s.ID == sampleId && s.IsActive);

            if (sample == null)
            {
                throw new KeyNotFoundException($"Sample {sampleId} not found.");
            }

            var headers = await _db.TestResultHeaders
                .Include(h => h.Parameters)
                .Where(h => h.SampleID == sampleId && h.IsActive)
                .ToListAsync();

            if (headers.Any())
            {
                var headerIds = headers.Select(h => h.ID).ToList();

                // 1. Remove parameters
                var pParams = await _db.TestResultParameters.Where(p => headerIds.Contains(p.TestResultHeaderID)).ToListAsync();
                _db.TestResultParameters.RemoveRange(pParams);

                // 2. Remove readings
                var readings = await _db.TestResultReadings.Where(r => headerIds.Contains(r.TestResultHeaderID)).ToListAsync();
                _db.TestResultReadings.RemoveRange(readings);

                // 3. Remove locations
                var locations = await _db.TestResultLocations.Where(l => headerIds.Contains(l.TestResultHeaderID)).ToListAsync();
                _db.TestResultLocations.RemoveRange(locations);

                // 4. Remove traverse points
                var points = await _db.TestResultTraversePoints.Where(tp => headerIds.Contains(tp.TestResultHeaderID)).ToListAsync();
                _db.TestResultTraversePoints.RemoveRange(points);

                // 5. Remove images
                var images = await _db.TestResultImages.Where(i => headerIds.Contains(i.TestResultHeaderID)).ToListAsync();
                _db.TestResultImages.RemoveRange(images);

                // 6. Remove observations
                var obs = await _db.TestResultObservations.Where(o => headerIds.Contains(o.TestResultHeaderID)).ToListAsync();
                _db.TestResultObservations.RemoveRange(obs);

                // 7. Remove checklist items
                var checklist = await _db.TestResultChecklistItems.Where(c => headerIds.Contains(c.TestResultHeaderID)).ToListAsync();
                _db.TestResultChecklistItems.RemoveRange(checklist);

                // 8. Collapse duplicate headers per (TestPlanID, TestID ?? LaboratoryTestID) and reset canonical header fields
                var groupedHeaders = headers.GroupBy(h => new { h.TestPlanID, MethodId = h.TestID ?? h.LaboratoryTestID });
                foreach (var group in groupedHeaders)
                {
                    var ordered = group.OrderBy(h => h.SequenceNo).ToList();
                    var primary = ordered.First();
                    primary.ExecutionExtraJson = null;
                    primary.PricingDimensionValue = null;
                    primary.LayoutSnapshotJson = null;
                    primary.LayoutTemplateId = null;
                    primary.LayoutVersion = null;
                    primary.Status = "Under Testing";
                    primary.IsOverallPass = null;
                    primary.StartedAt = null;
                    primary.CompletedAt = null;
                    primary.StartedBy = null;
                    primary.TestStartTime = null;
                    primary.TestEndTime = null;
                    primary.PerformedByName = null;
                    primary.PerformedById = null;
                    primary.ApprovedAt = null;
                    primary.ApprovedById = null;
                    primary.ApprovalHash = null;
                    primary.Remarks = null;
                    primary.ModifiedBy = loggedInUser.EmployeeID;
                    primary.ModifiedOn = DateTime.UtcNow;

                    if (ordered.Count > 1)
                    {
                        _db.TestResultHeaders.RemoveRange(ordered.Skip(1));
                    }
                }

                await _db.SaveChangesAsync();
            }

            // 9. Reset Sample status
            sample.SampleStatus = "Under Testing";
            sample.ModifiedBy = loggedInUser.EmployeeID;
            sample.ModifiedOn = DateTime.UtcNow;
            await _db.SaveChangesAsync();

            // 10. Re-populate clean parameter rows from the plan
            var planIds = sample.TestPlans.Select(tp => tp.ID).ToList();
            var reloadedHeadersCount = 0;
            foreach (var planId in planIds)
            {
                var autoRes = await AutoCreateHeadersFromPlanAsync(planId);
                reloadedHeadersCount += autoRes.HeadersCreated;
            }

            return new
            {
                Success = true,
                Message = $"Reset test execution data for Sample {sample.SampleNo}. Clean parameters re-populated.",
                HeadersReset = headers.Count,
                SampleStatus = sample.SampleStatus
            };
        }
    }
}
