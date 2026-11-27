using System.Linq.Dynamic.Core;
using LIMSApi.Data;
using LIMSApi.Dtos;
using LIMSApi.Helpers;
using LIMSApi.Models;
using LIMSApi.Repositories.Interface;
using Microsoft.EntityFrameworkCore;

namespace LIMSApi.Repositories
{
    public class TestLayoutTemplateRepository : ITestLayoutTemplateRepository
    {
        private readonly LIMSContext _context;
        private LoggedInUserDTO loggedInUser;

        public TestLayoutTemplateRepository(LIMSContext context)
        {
            _context = context;
            loggedInUser = LoggedInUserProvider.CurrentUser;
        }

        public async Task AddLayoutTemplate(TestLayoutTemplate model)
        {
            await _context.TestLayoutTemplates.AddAsync(model);
            await _context.SaveChangesAsync();
        }

        public async Task UpdateLayoutTemplate(TestLayoutTemplate model)
        {
            _context.TestLayoutTemplates.Update(model);
            await _context.SaveChangesAsync();
        }

        public async Task DeleteLayoutTemplate(TestLayoutTemplate model)
        {
            _context.TestLayoutTemplates.Update(model);
            await _context.SaveChangesAsync();
        }

        public async Task<TestLayoutTemplate?> GetLayoutTemplateById(long id)
        {
            var entity = await _context.TestLayoutTemplates
                .Include(x => x.LaboratoryTest)
                .Include(x => x.SubGroup)
                .Include(x => x.AnalysisType)
                .Include(x => x.Mappings)
                .FirstOrDefaultAsync(x => x.ID == id && x.IsActive && x.CompanyCode == loggedInUser.CompanyCode);

            if (entity != null)
            {
                entity.MappedTestIDs = entity.Mappings
                    .Where(m => m.IsActive)
                    .Select(m => m.LaboratoryTestID)
                    .Distinct()
                    .ToList();

                entity.MappedLeafNodes = entity.Mappings
                    .Where(m => m.IsActive)
                    .Select(m => new TestLayoutTemplateMappingItemDto
                    {
                        LaboratoryTestID = m.LaboratoryTestID,
                        LaboratoryTestSubGroupID = m.LaboratoryTestSubGroupID,
                        LaboratoryTestAnalysisTypeID = m.LaboratoryTestAnalysisTypeID,
                        TestMethodSpecificationID = m.TestMethodSpecificationID,
                        TestMethodName = m.TestMethodName,
                        LeafNode = m.LeafNode,
                        UniqueKey = m.LaboratoryTestAnalysisTypeID.HasValue
                            ? $"at_{m.LaboratoryTestAnalysisTypeID.Value}"
                            : (m.LaboratoryTestSubGroupID.HasValue ? $"sg_{m.LaboratoryTestSubGroupID.Value}" : $"lt_{m.LaboratoryTestID}")
                    })
                    .ToList();
            }

            return entity;
        }

        public async Task<TestLayoutTemplate?> GetLayoutByTestHierarchy(long? testId, long? subGroupId, long? analysisTypeId, string? leafNode, long? testMethodId = null, string? testMethodName = null, bool includeDrafts = false)
        {
            if (testId.HasValue && testId.Value > 0)
            {
                // Strict leaf-level mapped templates
                var mappedTemplateQuery = _context.TestLayoutTemplateMappings
                    .Where(m => m.IsActive && m.CompanyCode == loggedInUser.CompanyCode);

                if (analysisTypeId.HasValue && analysisTypeId.Value > 0)
                {
                    mappedTemplateQuery = mappedTemplateQuery.Where(m => m.LaboratoryTestAnalysisTypeID == analysisTypeId.Value);
                }
                else if (subGroupId.HasValue && subGroupId.Value > 0)
                {
                    mappedTemplateQuery = mappedTemplateQuery.Where(m => m.LaboratoryTestSubGroupID == subGroupId.Value && m.LaboratoryTestAnalysisTypeID == null);
                }
                else
                {
                    mappedTemplateQuery = mappedTemplateQuery.Where(m => m.LaboratoryTestID == testId.Value && m.LaboratoryTestSubGroupID == null && m.LaboratoryTestAnalysisTypeID == null);
                }

                var mappedTemplateIds = await mappedTemplateQuery
                    .Select(m => m.TestLayoutTemplateID)
                    .ToListAsync();

                var query = _context.TestLayoutTemplates
                    .AsNoTracking()
                    .Where(x => x.IsActive && x.CompanyCode == loggedInUser.CompanyCode && (x.Status == LayoutStatus.Published || (includeDrafts && x.Status == LayoutStatus.Draft)) &&
                               (x.LaboratoryTestID == testId.Value || mappedTemplateIds.Contains(x.ID)));

                // ── TIER 1: EXACT OR MAPPED MATCH (Leaf Node + Test Method Specification) ──
                if ((testMethodId.HasValue && testMethodId.Value > 0) || !string.IsNullOrWhiteSpace(testMethodName))
                {
                    var cleanMethodName = testMethodName?.Trim().ToLowerInvariant();

                    // Check mappings table first for exact method ID or method name match
                    var mappedTemplateIdByMethod = await _context.TestLayoutTemplateMappings
                        .Where(m => m.IsActive && m.CompanyCode == loggedInUser.CompanyCode &&
                                   (m.LaboratoryTestID == testId.Value) &&
                                   ((testMethodId.HasValue && m.TestMethodSpecificationID == testMethodId.Value) ||
                                    (!string.IsNullOrEmpty(cleanMethodName) && m.TestMethodName != null &&
                                     (m.TestMethodName.Trim().ToLower() == cleanMethodName ||
                                      m.TestMethodName.ToLower().Contains(cleanMethodName) ||
                                      cleanMethodName.Contains(m.TestMethodName.ToLower())))))
                        .OrderByDescending(m => (analysisTypeId.HasValue && analysisTypeId.Value > 0 && m.LaboratoryTestAnalysisTypeID == analysisTypeId.Value) || (subGroupId.HasValue && subGroupId.Value > 0 && m.LaboratoryTestSubGroupID == subGroupId.Value))
                        .ThenByDescending(m => m.IsDefault)
                        .ThenByDescending(m => m.ID)
                        .Select(m => m.TestLayoutTemplateID)
                        .FirstOrDefaultAsync();

                    if (mappedTemplateIdByMethod > 0)
                    {
                        var mappedMatch = await _context.TestLayoutTemplates
                            .AsNoTracking()
                            .FirstOrDefaultAsync(x => x.ID == mappedTemplateIdByMethod && x.IsActive && x.CompanyCode == loggedInUser.CompanyCode && (x.Status == LayoutStatus.Published || (includeDrafts && x.Status == LayoutStatus.Draft)));
                        // A method-only mapping must not hide a layout made for this method AND this exact leaf
                        bool leafMatches = mappedMatch != null &&
                            ((analysisTypeId.HasValue && analysisTypeId.Value > 0) ? mappedMatch.LaboratoryTestAnalysisTypeID == analysisTypeId.Value
                            : (subGroupId.HasValue && subGroupId.Value > 0) ? mappedMatch.LaboratoryTestSubGroupID == subGroupId.Value
                            : true);
                        bool betterLeafLayoutExists = !leafMatches && await query.AnyAsync(x =>
                            ((testMethodId.HasValue && x.TestMethodSpecificationID == testMethodId.Value)) &&
                            ((analysisTypeId.HasValue && analysisTypeId.Value > 0 && x.LaboratoryTestAnalysisTypeID == analysisTypeId.Value) ||
                             (!(analysisTypeId.HasValue && analysisTypeId.Value > 0) && subGroupId.HasValue && subGroupId.Value > 0 && x.LaboratoryTestSubGroupID == subGroupId.Value)));
                        if (mappedMatch != null && !betterLeafLayoutExists) return mappedMatch;
                    }

                    // Heuristic standard match for Tensile Test (LaboratoryTestID == 1)
                    if (testId.Value == 1)
                    {
                        if (testMethodId == 8 || testMethodId == 10010 || (!string.IsNullOrEmpty(cleanMethodName) && (cleanMethodName.Contains("370") || cleanMethodName.Contains("e8"))))
                        {
                            var t5 = await _context.TestLayoutTemplates
                                .AsNoTracking()
                                .FirstOrDefaultAsync(x => x.ID == 5 && x.IsActive && x.CompanyCode == loggedInUser.CompanyCode && (x.Status == LayoutStatus.Published || (includeDrafts && x.Status == LayoutStatus.Draft)));
                            if (t5 != null) return t5;
                        }
                        if (testMethodId == 6 || testMethodId == 10033 || testMethodId == 2 || (!string.IsNullOrEmpty(cleanMethodName) && cleanMethodName.Contains("1608")))
                        {
                            var t13 = await _context.TestLayoutTemplates
                                .AsNoTracking()
                                .FirstOrDefaultAsync(x => x.ID == 10013 && x.IsActive && x.CompanyCode == loggedInUser.CompanyCode && (x.Status == LayoutStatus.Published || (includeDrafts && x.Status == LayoutStatus.Draft)));
                            if (t13 != null) return t13;
                        }
                    }

                    var methodCandidates = query
                        .Where(x => (testMethodId.HasValue && x.TestMethodSpecificationID == testMethodId.Value) ||
                                    (!string.IsNullOrEmpty(cleanMethodName) && x.TestMethodName != null &&
                                     (x.TestMethodName.Trim().ToLower() == cleanMethodName ||
                                      x.TestMethodName.ToLower().Contains(cleanMethodName) ||
                                      cleanMethodName.Contains(x.TestMethodName.ToLower()))));

                    // Most specific first: a layout for this method AND this exact leaf (analysis type / sub-group)
                    // beats a default layout of the same method that was saved for another sub-group.
                    var leafScoped = (analysisTypeId.HasValue && analysisTypeId.Value > 0)
                        ? methodCandidates.Where(x => x.LaboratoryTestAnalysisTypeID == analysisTypeId.Value)
                        : (subGroupId.HasValue && subGroupId.Value > 0)
                            ? methodCandidates.Where(x => x.LaboratoryTestSubGroupID == subGroupId.Value)
                            : null;
                    if (leafScoped != null)
                    {
                        var leafMethodMatch = await leafScoped
                            .OrderByDescending(x => x.IsDefault)
                            .ThenByDescending(x => x.ID)
                            .FirstOrDefaultAsync();
                        if (leafMethodMatch != null) return leafMethodMatch;
                    }

                    var methodExactMatch = await methodCandidates
                        .OrderByDescending(x => x.IsDefault)
                        .ThenByDescending(x => x.ID)
                        .FirstOrDefaultAsync();

                    if (methodExactMatch != null) return methodExactMatch;
                }

                // ── TIER 2: MATCH BY LEAF NODE (Generic across methods) ──
                // Level 1: Strict match on AnalysisType (Chemical / 3-Level Leaf node)
                if (analysisTypeId.HasValue && analysisTypeId.Value > 0)
                {
                    var match = await query
                        .Where(x => x.LaboratoryTestAnalysisTypeID == analysisTypeId.Value || mappedTemplateIds.Contains(x.ID))
                        .OrderByDescending(x => x.IsDefault)
                        .ThenByDescending(x => x.ID)
                        .FirstOrDefaultAsync();

                    if (match != null) return match;
                }

                // Level 2: Match on SubGroup (General / 2-Level Leaf node)
                if (subGroupId.HasValue && subGroupId.Value > 0)
                {
                    var match = await query
                        .Where(x => x.LaboratoryTestSubGroupID == subGroupId.Value || mappedTemplateIds.Contains(x.ID))
                        .OrderByDescending(x => x.IsDefault)
                        .ThenByDescending(x => x.ID)
                        .FirstOrDefaultAsync();

                    if (match != null) return match;
                }

                // Level 3: Match on LeafNode string path
                if (!string.IsNullOrWhiteSpace(leafNode))
                {
                    var trimmedLeaf = leafNode.Trim();
                    var match = await query
                        .Where(x => (x.ApplyToLeaf && x.LeafNode != null && x.LeafNode.Trim() == trimmedLeaf) || mappedTemplateIds.Contains(x.ID))
                        .OrderByDescending(x => x.IsDefault)
                        .ThenByDescending(x => x.ID)
                        .FirstOrDefaultAsync();

                    if (match != null) return match;
                }

                // Level 4: Default layout for this Test
                var defaultMatch = await query
                    .Where(x => x.IsDefault)
                    .OrderByDescending(x => x.ID)
                    .FirstOrDefaultAsync();

                if (defaultMatch != null) return defaultMatch;

                // Level 5: Most recent layout for this Test
                var recentMatch = await query
                    .OrderByDescending(x => x.ID)
                    .FirstOrDefaultAsync();

                if (recentMatch != null) return recentMatch;
            }

            // ── TIER 3: GLOBAL DEFAULT FALLBACK ──
            var globalDefault = await _context.TestLayoutTemplates
                .AsNoTracking()
                .Where(x => x.IsActive && x.CompanyCode == loggedInUser.CompanyCode && (x.Status == LayoutStatus.Published || (includeDrafts && x.Status == LayoutStatus.Draft))
                         && x.IsGlobalDefault)
                .OrderByDescending(x => x.IsGlobalDefault)
                .ThenByDescending(x => x.IsDefault)
                .ThenByDescending(x => x.ID)
                .FirstOrDefaultAsync();

            return globalDefault;
        }

        public async Task<PagedResponse<object>> GetAllLayoutTemplates(PageFilter filter)
        {
            var query = (from t in _context.TestLayoutTemplates
                         where t.IsActive && t.CompanyCode == loggedInUser.CompanyCode
                         select new
                         {
                             t.ID,
                             t.LayoutCode,
                             t.LayoutName,
                             t.Revision,
                             t.Version,
                             t.Status,
                             t.IsDefault,
                             t.IsGlobalDefault,
                             t.LaboratoryTestID,
                             LaboratoryTestName = t.LaboratoryTest != null ? t.LaboratoryTest.Name : (t.IsGlobalDefault ? "Global Default (All Tests)" : "Unassigned"),
                             MappedTestCount = t.Mappings.Count(m => m.IsActive),
                              IsChemicalTest = t.LaboratoryTest != null && t.LaboratoryTest.IsChemicalTest,
                              DepartmentName = (t.LaboratoryTest != null && t.LaboratoryTest.IsChemicalTest) ? "Chemical" : "General",
                             t.LaboratoryTestSubGroupID,
                             SubGroupName = t.SubGroup != null ? t.SubGroup.Name : "",
                             t.LaboratoryTestAnalysisTypeID,
                             AnalysisTypeName = t.AnalysisType != null ? t.AnalysisType.Name : "",
                             t.TestMethodSpecificationID,
                             t.TestMethodName,
                             t.LeafNode,
                             t.ApplyToLeaf,
                             t.SectionCount,
                             t.ArchetypeSummary,
                             t.CreatedOn,
                             t.ModifiedOn
                         }).AsQueryable().ApplyFilters(filter.Filter);

            if (!string.IsNullOrWhiteSpace(filter.searchTerm))
            {
                var search = filter.searchTerm.Trim();
                query = query.Where(x =>
                    (x.LayoutCode != null && x.LayoutCode.Contains(search))
                    || (x.LayoutName != null && x.LayoutName.Contains(search))
                    || (x.LaboratoryTestName != null && x.LaboratoryTestName.Contains(search))
                    || (x.TestMethodName != null && x.TestMethodName.Contains(search))
                    || (x.SubGroupName != null && x.SubGroupName.Contains(search))
                    || (x.AnalysisTypeName != null && x.AnalysisTypeName.Contains(search))
                    || (x.Revision != null && x.Revision.Contains(search))
                    || (x.ArchetypeSummary != null && x.ArchetypeSummary.Contains(search))
                    || (x.LeafNode != null && x.LeafNode.Contains(search))
                );
            }

            var totalCount = await query.CountAsync();

            if (!string.IsNullOrWhiteSpace(filter.SortByColumn) && !string.IsNullOrWhiteSpace(filter.SortOrder))
            {
                query = query.OrderBy($"{filter.SortByColumn} {filter.SortOrder}");
            }
            else
            {
                query = query.OrderByDescending(x => x.ID);
            }

            var pagedData = await query
                .Skip((filter.PageNumber - 1) * filter.PageSize)
                .Take(filter.PageSize)
                .ToListAsync<object>();

            return new PagedResponse<object>(pagedData, totalCount, filter.PageNumber, filter.PageSize);
        }

        public async Task<List<DropdwonSelector>> GetLayoutDropdown(long? testId, string? searchTerm, int pageNo, int pageSize)
        {
            var query = _context.TestLayoutTemplates
                .Where(x => x.IsActive && x.CompanyCode == loggedInUser.CompanyCode);

            if (testId.HasValue && testId.Value > 0)
            {
                query = query.Where(x => x.LaboratoryTestID == testId.Value || x.IsGlobalDefault);
            }

            if (!string.IsNullOrWhiteSpace(searchTerm))
            {
                var term = searchTerm.Trim();
                query = query.Where(x => x.LayoutName.Contains(term) || x.LayoutCode.Contains(term));
            }

            return await query
                .OrderBy(x => x.LayoutName)
                .Skip((pageNo - 1) * pageSize)
                .Take(pageSize)
                .Select(x => new DropdwonSelector
                {
                    Id = x.ID,
                    Name = $"{x.LayoutName} (Rev {x.Revision}){(x.IsDefault ? " [Default]" : "")}"
                })
                .ToListAsync();
        }

        public async Task ResetDefaultLayouts(long? testId, long? analysisTypeId, long currentId)
        {
            var query = _context.TestLayoutTemplates
                .Where(x => x.IsActive && x.CompanyCode == loggedInUser.CompanyCode
                         && x.ID != currentId && x.IsDefault);

            if (testId.HasValue && testId.Value > 0)
            {
                query = query.Where(x => x.LaboratoryTestID == testId.Value);
                if (analysisTypeId.HasValue && analysisTypeId.Value > 0)
                {
                    query = query.Where(x => x.LaboratoryTestAnalysisTypeID == analysisTypeId.Value);
                }
            }
            else
            {
                query = query.Where(x => x.LaboratoryTestID == null || x.IsGlobalDefault);
            }

            var existingDefaults = await query.ToListAsync();
            foreach (var item in existingDefaults)
            {
                item.IsDefault = false;
                item.ModifiedOn = DateTime.UtcNow;
                item.ModifiedBy = loggedInUser.EmployeeID;
            }

            if (existingDefaults.Count > 0)
            {
                await _context.SaveChangesAsync();
            }
        }

        /// <summary>
        /// When a revision is published, every other active revision of the same layout lineage
        /// (same LayoutCode + same target test + same test method + same global flag) becomes
        /// Superseded and loses its default flag, so only one live revision exists per layout.
        /// </summary>
        public async Task SupersedeOtherRevisions(TestLayoutTemplate current)
        {
            if (current == null || string.IsNullOrWhiteSpace(current.LayoutCode)) return;

            var others = await _context.TestLayoutTemplates
                .Where(x => x.IsActive && x.CompanyCode == loggedInUser.CompanyCode
                         && x.ID != current.ID
                         && x.LayoutCode == current.LayoutCode
                         && x.LaboratoryTestID == current.LaboratoryTestID
                         && x.TestMethodSpecificationID == current.TestMethodSpecificationID
                         && x.IsGlobalDefault == current.IsGlobalDefault
                         && x.Status != LayoutStatus.Superseded)
                .ToListAsync();

            foreach (var item in others)
            {
                item.Status = LayoutStatus.Superseded;
                item.IsDefault = false;
                item.ModifiedOn = DateTime.UtcNow;
                item.ModifiedBy = loggedInUser.EmployeeID;
            }

            if (others.Count > 0)
            {
                await _context.SaveChangesAsync();
            }
        }

        public async Task<List<long>> GetMappedTestIds(long templateId)
        {
            return await _context.TestLayoutTemplateMappings
                .Where(m => m.IsActive && m.CompanyCode == loggedInUser.CompanyCode && m.TestLayoutTemplateID == templateId)
                .Select(m => m.LaboratoryTestID)
                .ToListAsync();
        }

        public async Task SyncMappedTests(long templateId, List<long> testIds, long? testMethodId = null, string? testMethodName = null)
        {
            var existing = await _context.TestLayoutTemplateMappings
                .Where(m => m.TestLayoutTemplateID == templateId && m.CompanyCode == loggedInUser.CompanyCode)
                .ToListAsync();

            var toKeep = new HashSet<long>(testIds ?? new List<long>());

            foreach (var map in existing)
            {
                if (!toKeep.Contains(map.LaboratoryTestID))
                {
                    map.IsActive = false;
                    map.ModifiedOn = DateTime.UtcNow;
                    map.ModifiedBy = loggedInUser.EmployeeID;
                }
                else
                {
                    map.IsActive = true;
                    map.TestMethodSpecificationID = testMethodId;
                    map.TestMethodName = testMethodName;
                    toKeep.Remove(map.LaboratoryTestID);
                }
            }

            foreach (var newTestId in toKeep)
            {
                if (newTestId > 0)
                {
                    await _context.TestLayoutTemplateMappings.AddAsync(new TestLayoutTemplateMapping
                    {
                        TestLayoutTemplateID = templateId,
                        LaboratoryTestID = newTestId,
                        TestMethodSpecificationID = testMethodId,
                        TestMethodName = testMethodName,
                        IsDefault = true,
                        IsActive = true,
                        CompanyCode = loggedInUser.CompanyCode,
                        CreatedBy = loggedInUser.EmployeeID,
                        CreatedOn = DateTime.UtcNow
                    });
                }
            }

            await _context.SaveChangesAsync();
        }

        public async Task<List<TestLayoutTemplateMappingItemDto>> GetMappedLeafNodes(long templateId)
        {
            return await _context.TestLayoutTemplateMappings
                .Where(m => m.IsActive && m.CompanyCode == loggedInUser.CompanyCode && m.TestLayoutTemplateID == templateId)
                .Select(m => new TestLayoutTemplateMappingItemDto
                {
                    LaboratoryTestID = m.LaboratoryTestID,
                    LaboratoryTestSubGroupID = m.LaboratoryTestSubGroupID,
                    LaboratoryTestAnalysisTypeID = m.LaboratoryTestAnalysisTypeID,
                    TestMethodSpecificationID = m.TestMethodSpecificationID,
                    TestMethodName = m.TestMethodName,
                    LeafNode = m.LeafNode,
                    UniqueKey = m.LaboratoryTestAnalysisTypeID.HasValue
                        ? $"at_{m.LaboratoryTestAnalysisTypeID.Value}"
                        : (m.LaboratoryTestSubGroupID.HasValue ? $"sg_{m.LaboratoryTestSubGroupID.Value}" : $"lt_{m.LaboratoryTestID}")
                })
                .ToListAsync();
        }

        public async Task SyncMappedLeafNodes(long templateId, List<TestLayoutTemplateMappingItemDto> leafNodes)
        {
            var existing = await _context.TestLayoutTemplateMappings
                .Where(m => m.TestLayoutTemplateID == templateId && m.CompanyCode == loggedInUser.CompanyCode)
                .ToListAsync();

            var incomingList = leafNodes ?? new List<TestLayoutTemplateMappingItemDto>();

            string GetLeafKey(long testId, long? sgId, long? atId) => $"{testId}_{sgId ?? 0}_{atId ?? 0}";

            // Last incoming item wins per leaf key (carries the test method for Tier-1 resolution)
            var incomingByKey = new Dictionary<string, TestLayoutTemplateMappingItemDto>();
            foreach (var l in incomingList)
            {
                incomingByKey[GetLeafKey(l.LaboratoryTestID, l.LaboratoryTestSubGroupID, l.LaboratoryTestAnalysisTypeID)] = l;
            }
            var incomingKeys = new HashSet<string>(incomingByKey.Keys);

            foreach (var map in existing)
            {
                var key = GetLeafKey(map.LaboratoryTestID, map.LaboratoryTestSubGroupID, map.LaboratoryTestAnalysisTypeID);
                if (!incomingByKey.TryGetValue(key, out var incoming))
                {
                    map.IsActive = false;
                    map.ModifiedOn = DateTime.UtcNow;
                    map.ModifiedBy = loggedInUser.EmployeeID;
                }
                else
                {
                    map.IsActive = true;
                    map.LeafNode = incoming.LeafNode ?? map.LeafNode;
                    map.TestMethodSpecificationID = incoming.TestMethodSpecificationID;
                    map.TestMethodName = incoming.TestMethodName;
                    map.ModifiedOn = DateTime.UtcNow;
                    map.ModifiedBy = loggedInUser.EmployeeID;
                    incomingKeys.Remove(key);
                }
            }

            foreach (var key in incomingKeys)
            {
                var item = incomingByKey[key];
                if (item.LaboratoryTestID <= 0) continue;
                await _context.TestLayoutTemplateMappings.AddAsync(new TestLayoutTemplateMapping
                {
                    TestLayoutTemplateID = templateId,
                    LaboratoryTestID = item.LaboratoryTestID,
                    LaboratoryTestSubGroupID = item.LaboratoryTestSubGroupID,
                    LaboratoryTestAnalysisTypeID = item.LaboratoryTestAnalysisTypeID,
                    TestMethodSpecificationID = item.TestMethodSpecificationID,
                    TestMethodName = item.TestMethodName,
                    LeafNode = item.LeafNode,
                    IsDefault = true,
                    IsActive = true,
                    CompanyCode = loggedInUser.CompanyCode,
                    CreatedBy = loggedInUser.EmployeeID,
                    CreatedOn = DateTime.UtcNow
                });
            }

            await _context.SaveChangesAsync();
        }
    }
}
