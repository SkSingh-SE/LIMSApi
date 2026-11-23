using System.Text.Json;
using LIMSApi.Dtos;
using LIMSApi.Helpers;
using LIMSApi.Models;
using LIMSApi.Repositories.Interface;
using LIMSApi.Services.Interface;

namespace LIMSApi.Services
{
    public class TestLayoutTemplateService : ITestLayoutTemplateService
    {
        private readonly ITestLayoutTemplateRepository _repository;
        private readonly ILogger<TestLayoutTemplateService> _logger;
        private readonly IWebHostEnvironment _env;
        private LoggedInUserDTO loggedInUser;

        public TestLayoutTemplateService(
            ITestLayoutTemplateRepository repository,
            ILogger<TestLayoutTemplateService> logger,
            IWebHostEnvironment env)
        {
            _repository = repository;
            _logger = logger;
            _env = env;
            loggedInUser = LoggedInUserProvider.CurrentUser;
        }

        public async Task CreateLayoutTemplate(TestLayoutTemplate model)
        {
            Validate(model);
            EnrichSummaryFromConfig(model);

            model.CreatedOn = DateTime.UtcNow;
            model.CreatedBy = loggedInUser.EmployeeID;
            model.CompanyCode = loggedInUser.CompanyCode;
            model.IsActive = true;

            if (string.IsNullOrWhiteSpace(model.LayoutCode))
            {
                model.LayoutCode = model.IsGlobalDefault
                    ? $"TL-GLOBAL-{DateTime.UtcNow:yyyyMMddHHmmss}"
                    : $"TL-TEST{model.LaboratoryTestID}-{DateTime.UtcNow:yyyyMMddHHmmss}";
            }

            await _repository.AddLayoutTemplate(model);

            await SyncMappingsAsync(model, model.ID, isUpdate: false);

            if (model.Status == LayoutStatus.Published)
            {
                await _repository.SupersedeOtherRevisions(model);
            }

            if (model.IsDefault && model.Status == LayoutStatus.Published)
            {
                await _repository.ResetDefaultLayouts(model.LaboratoryTestID, model.LaboratoryTestAnalysisTypeID, model.ID);
            }

            _logger.LogInformation("Layout template '{LayoutName}' (ID: {ID}) created successfully.", model.LayoutName, model.ID);
        }

        public async Task ModifyLayoutTemplate(TestLayoutTemplate model)
        {
            if (model.ID <= 0)
                throw new ArgumentException("Layout template ID is required for update.");

            Validate(model);
            EnrichSummaryFromConfig(model);

            var existing = await _repository.GetLayoutTemplateById(model.ID);
            if (existing == null)
                throw new InvalidOperationException($"Layout template with ID {model.ID} not found.");

            existing.LayoutName = model.LayoutName;
            existing.LayoutCode = model.LayoutCode;
            existing.Revision = model.Revision;
            existing.Version = model.Version;
            existing.Status = model.Status;
            existing.IsDefault = model.IsDefault;
            existing.IsGlobalDefault = model.IsGlobalDefault;
            existing.LaboratoryTestID = model.LaboratoryTestID;
            existing.LaboratoryTestSubGroupID = model.LaboratoryTestSubGroupID;
            existing.LaboratoryTestAnalysisTypeID = model.LaboratoryTestAnalysisTypeID;
            existing.TestMethodSpecificationID = model.TestMethodSpecificationID;
            existing.TestMethodName = model.TestMethodName;
            existing.LeafNode = model.LeafNode;
            existing.ApplyToLeaf = model.ApplyToLeaf;
            existing.SectionCount = model.SectionCount;
            existing.ArchetypeSummary = model.ArchetypeSummary;
            existing.LayoutConfigJson = model.LayoutConfigJson;
            existing.OutputPayloadSchemaJson = model.OutputPayloadSchemaJson;

            existing.ModifiedOn = DateTime.UtcNow;
            existing.ModifiedBy = loggedInUser.EmployeeID;

            await _repository.UpdateLayoutTemplate(existing);

            await SyncMappingsAsync(model, existing.ID, isUpdate: true);

            if (existing.Status == LayoutStatus.Published)
            {
                await _repository.SupersedeOtherRevisions(existing);
            }

            if (existing.IsDefault && existing.Status == LayoutStatus.Published)
            {
                await _repository.ResetDefaultLayouts(existing.LaboratoryTestID, existing.LaboratoryTestAnalysisTypeID, existing.ID);
            }

            _logger.LogInformation("Layout template '{LayoutName}' (ID: {ID}) updated successfully.", existing.LayoutName, existing.ID);
        }

        public async Task RemoveLayoutTemplate(long id)
        {
            var existing = await _repository.GetLayoutTemplateById(id);
            if (existing == null)
                throw new InvalidOperationException($"Layout template with ID {id} not found.");

            existing.IsActive = false;
            existing.ModifiedOn = DateTime.UtcNow;
            existing.ModifiedBy = loggedInUser.EmployeeID;

            await _repository.DeleteLayoutTemplate(existing);
            _logger.LogInformation("Layout template ID {ID} soft-deleted.", id);
        }

        public async Task<TestLayoutTemplate?> GetLayoutTemplateDetails(long id)
        {
            var entity = await _repository.GetLayoutTemplateById(id);
            if (entity != null)
            {
                entity.MappedTestIDs = await _repository.GetMappedTestIds(entity.ID);
                entity.MappedLeafNodes = await _repository.GetMappedLeafNodes(entity.ID);
            }
            return entity;
        }

        public async Task<TestLayoutTemplate?> GetLayoutByHierarchy(long? testId, long? subGroupId, long? analysisTypeId, string? leafNode, long? testMethodId = null, string? testMethodName = null, bool includeDrafts = false)
        {
            var entity = await _repository.GetLayoutByTestHierarchy(testId, subGroupId, analysisTypeId, leafNode, testMethodId, testMethodName, includeDrafts);
            if (entity != null)
            {
                entity.MappedTestIDs = await _repository.GetMappedTestIds(entity.ID);
                entity.MappedLeafNodes = await _repository.GetMappedLeafNodes(entity.ID);
            }
            return entity;
        }

        public async Task<PagedResponse<object>> FetchLayoutTemplateList(PageFilter filter)
        {
            return await _repository.GetAllLayoutTemplates(filter);
        }

        public async Task<List<DropdwonSelector>> GetLayoutTemplateDropdown(long? testId, string? searchTerm, int pageNo, int pageSize)
        {
            return await _repository.GetLayoutDropdown(testId, searchTerm, pageNo, pageSize);
        }

        private static void Validate(TestLayoutTemplate model)
        {
            if (!model.IsGlobalDefault && (!model.LaboratoryTestID.HasValue || model.LaboratoryTestID.Value <= 0))
            {
                if (model.MappedTestIDs == null || !model.MappedTestIDs.Any())
                {
                    throw new ArgumentException("Laboratory Test ID or Global Default flag is required.");
                }
            }

            if (string.IsNullOrWhiteSpace(model.LayoutName))
                throw new ArgumentException("Layout Name is mandatory.");

            if (string.IsNullOrWhiteSpace(model.LayoutConfigJson))
                throw new ArgumentException("Layout Configuration JSON is mandatory.");

            if (string.IsNullOrWhiteSpace(model.Status))
                model.Status = LayoutStatus.Published;
            if (!LayoutStatus.All.Contains(model.Status))
                throw new ArgumentException($"Invalid layout status '{model.Status}'. Allowed: {string.Join(", ", LayoutStatus.All)}.");
        }

        /// <summary>Mapping rows carry the layout's test method so method-level (Tier 1) resolution works for every mapped leaf.</summary>
        private async Task SyncMappingsAsync(TestLayoutTemplate model, long templateId, bool isUpdate)
        {
            // Leaf-node sync only when leaf nodes are actually sent. An empty leaf list on update used to
            // deactivate every mapping, including the primary test's own row; fall back to test-level sync instead.
            if (model.MappedLeafNodes != null && model.MappedLeafNodes.Any())
            {
                var nodes = model.MappedLeafNodes.ToList();
                // The layout's own target must stay mapped alongside the additional leaves
                if (!model.IsGlobalDefault && model.LaboratoryTestID.HasValue && model.LaboratoryTestID.Value > 0
                    && !nodes.Any(n => n.LaboratoryTestID == model.LaboratoryTestID.Value
                                    && n.LaboratoryTestSubGroupID == model.LaboratoryTestSubGroupID
                                    && n.LaboratoryTestAnalysisTypeID == model.LaboratoryTestAnalysisTypeID))
                {
                    nodes.Add(new TestLayoutTemplateMappingItemDto
                    {
                        LaboratoryTestID = model.LaboratoryTestID.Value,
                        LaboratoryTestSubGroupID = model.LaboratoryTestSubGroupID,
                        LaboratoryTestAnalysisTypeID = model.LaboratoryTestAnalysisTypeID,
                        LeafNode = model.LeafNode
                    });
                }
                foreach (var node in nodes)
                {
                    node.TestMethodSpecificationID ??= model.TestMethodSpecificationID;
                    node.TestMethodName ??= string.IsNullOrWhiteSpace(model.TestMethodName) ? null : model.TestMethodName;
                }
                await _repository.SyncMappedLeafNodes(templateId, nodes);
            }
            else if (model.MappedTestIDs != null && (isUpdate || model.MappedTestIDs.Any()))
            {
                var methodName = string.IsNullOrWhiteSpace(model.TestMethodName) ? null : model.TestMethodName;
                await _repository.SyncMappedTests(templateId, model.MappedTestIDs, model.TestMethodSpecificationID, methodName);
            }
        }

        private static void EnrichSummaryFromConfig(TestLayoutTemplate model)
        {
            try
            {
                using var doc = JsonDocument.Parse(model.LayoutConfigJson);
                var root = doc.RootElement;

                if (root.TryGetProperty("sections", out var sectionsElem) && sectionsElem.ValueKind == JsonValueKind.Array)
                {
                    model.SectionCount = sectionsElem.GetArrayLength();

                    var types = new HashSet<string>();
                    foreach (var sec in sectionsElem.EnumerateArray())
                    {
                        if (sec.TryGetProperty("type", out var typeElem))
                        {
                            var t = typeElem.GetString();
                            if (!string.IsNullOrWhiteSpace(t))
                            {
                                types.Add(t);
                            }
                        }
                    }

                    if (types.Count > 0)
                    {
                        model.ArchetypeSummary = string.Join(", ", types);
                    }
                }
            }
            catch
            {
                // Fallback to existing or 0 if JSON parse encounters partial malformed string
            }
        }

        public async Task<string> UploadLayoutImage(long id, IFormFile file)
        {
            if (file == null || file.Length == 0)
                throw new ArgumentException("File is required and cannot be empty.");

            if (file.Length > 10L * 1024 * 1024)
                throw new ArgumentException("Image file size exceeds the 10 MB limit.");

            // Centralized validation — extension check, blocked extensions, MIME match, magic bytes
            var validationError = await FileUploadValidator.ValidateAsync(file);
            if (validationError != null)
                throw new ArgumentException(validationError);

            var extension = Path.GetExtension(file.FileName)?.ToLowerInvariant();
            if (string.IsNullOrEmpty(extension) || (extension != ".png" && extension != ".jpg" && extension != ".jpeg"))
                throw new ArgumentException("Only PNG and JPG/JPEG image formats are allowed for layout sketches.");

            var webRoot = _env.WebRootPath ?? Path.Combine(_env.ContentRootPath, "wwwroot");
            var uploadDir = Path.Combine(webRoot, "Uploads", "layout-images");
            if (!Directory.Exists(uploadDir))
            {
                Directory.CreateDirectory(uploadDir);
            }

            var fileName = $"layout_{id}_{Guid.NewGuid():N}{extension}";
            var filePath = Path.Combine(uploadDir, fileName);

            using (var stream = new FileStream(filePath, FileMode.Create))
            {
                await file.CopyToAsync(stream);
            }

            var relativeUrl = $"/Uploads/layout-images/{fileName}";
            _logger.LogInformation("Layout image uploaded for layout ID {LayoutId}: {FileName}", id, fileName);
            return relativeUrl;
        }
    }
}
