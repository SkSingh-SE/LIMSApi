using System.Linq;
using System.Linq.Dynamic.Core;
using LIMSApi.Data;
using LIMSApi.Dtos;
using LIMSApi.Helpers;
using LIMSApi.Models;
using LIMSApi.Repositories.Interface;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace LIMSApi.Repositories
{
    public class SpecificationHeaderRepository : ISpecificationHeaderRepository
    {
        private readonly LIMSContext _context;
        private LoggedInUserDTO loggedInUser;
        public SpecificationHeaderRepository(LIMSContext context)
        {
            _context = context;
            loggedInUser = LoggedInUserProvider.CurrentUser;
        }

        public async Task AddSpecificationHeader(SpecificationHeader model)
        {
            await _context.SpecificationHeaders.AddAsync(model);
            await _context.SaveChangesAsync();
        }

        public async Task DeleteSpecificationHeader(long id)
        {
            var existingSpecificationHeader = await _context.SpecificationHeaders.FirstOrDefaultAsync(x => x.ID == id && x.IsActive);
            if (existingSpecificationHeader != null)
            {
                existingSpecificationHeader.IsActive = false;
                existingSpecificationHeader.ModifiedOn = DateTime.UtcNow;
                _context.SpecificationHeaders.Update(existingSpecificationHeader);
                await _context.SaveChangesAsync();
            }
        }

        public async Task<SpecificationHeader?> GetSpecificationHeaderById(long id)
        {
            // AsSplitQuery: prevents Cartesian explosion from multiple ThenInclude chains on
            // the same Grades/SpecificationLines collections. EF Core issues separate SQL queries
            // per Include chain instead of a single mega-JOIN that multiplies rows.
            return await _context.SpecificationHeaders
                 .AsSplitQuery()
                 .Include(x => x.Grades)
                     .ThenInclude(g => g.MetalClassification)
                 .Include(x => x.Grades)
                     .ThenInclude(sl => sl.SpecificationLines)
                         .ThenInclude(l => l.Parameter)
                 .Include(x => x.Grades)
                     .ThenInclude(sl => sl.SpecificationLines)
                         .ThenInclude(l => l.TestMethodMappings)
                 .Include(x => x.HeaderParameters)
                     .ThenInclude(hp => hp.Parameter)
                 .Include(x => x.HeaderParameters)
                     .ThenInclude(hp => hp.ParameterUnit)
                 .FirstOrDefaultAsync(x => x.ID == id && x.IsActive);
        }

        /// <summary>Header + header parameters + grades, without specification lines (lazy loading).</summary>
        public async Task<SpecificationHeader?> GetSpecificationHeaderSummaryById(long id)
        {
            return await _context.SpecificationHeaders
                 .AsNoTracking()
                 .AsSplitQuery()
                 .Include(x => x.Grades)
                     .ThenInclude(g => g.MetalClassification)
                 .Include(x => x.HeaderParameters)
                     .ThenInclude(hp => hp.Parameter)
                 .Include(x => x.HeaderParameters)
                     .ThenInclude(hp => hp.ParameterUnit)
                 .FirstOrDefaultAsync(x => x.ID == id && x.IsActive);
        }

        /// <summary>Saved line count per grade of a specification header.</summary>
        public async Task<Dictionary<long, int>> GetLineCountsByGrade(long headerId)
        {
            return await _context.SpecificationGrades
                .AsNoTracking()
                .Where(g => g.SpecificationHeaderID == headerId)
                .Select(g => new { g.ID, Count = g.SpecificationLines.Count() })
                .ToDictionaryAsync(x => x.ID, x => x.Count);
        }

        /// <summary>Specification lines of one grade, with the same includes as GetSpecificationHeaderById.</summary>
        public async Task<List<SpecificationLine>> GetGradeSpecificationLines(long gradeId)
        {
            return await _context.SpecificationLines
                .AsNoTracking()
                .AsSplitQuery()
                .Include(l => l.Parameter)
                .Include(l => l.TestMethodMappings)
                .Where(l => l.SpecificationGradeID == gradeId)
                .OrderBy(l => l.ID)
                .ToListAsync();
        }

        public async Task UpdateSpecificationHeader(SpecificationHeader model)
        {
            _context.SpecificationHeaders.Update(model);
            await _context.SaveChangesAsync();
        }

        /// <summary>
        /// Ultra-fast standalone pre-fetch of SpecificationHeader IDs matched by child/related entities
        /// (Grades, UNS steel numbers, and Test Method specifications).
        /// Executes separate indexed queries in &lt;5ms, avoiding Cartesian products and
        /// 4-level deep correlated subqueries inside main queries.
        /// </summary>
        private async Task<List<long>> GetMatchedHeaderIdsFromRelatedEntities(string searchTerm)
        {
            if (string.IsNullOrWhiteSpace(searchTerm)) return new List<long>();
            var trimmed = searchTerm.Trim();

            // 1. Fast indexed search in SpecificationGrades (~500 rows total, < 2ms)
            // Matches grade name (e.g. "E 250 A", "316L", "CR1", "Grade A") or UNS steel number
            var gradeHeaderIds = await _context.SpecificationGrades
                .AsNoTracking()
                .Where(g => (g.Grade != null && g.Grade.Contains(trimmed))
                         || (g.UNSSteelNumber != null && g.UNSSteelNumber.Contains(trimmed)))
                .Select(g => g.SpecificationHeaderID)
                .Distinct()
                .ToListAsync();

            // 2. Fast search in TestMethodSpecifications (~100 rows total, < 1ms)
            // Matches test method standard/title (e.g. "1608", "IS 1608")
            var testMethodIds = await _context.TestMethodSpecifications
                .AsNoTracking()
                .Where(tms => (tms.TestMethodStandard != null && tms.TestMethodStandard.Contains(trimmed))
                           || (tms.DisplayTitle != null && tms.DisplayTitle.Contains(trimmed))
                           || (tms.Name != null && tms.Name.Contains(trimmed)))
                .Select(tms => tms.ID)
                .ToListAsync();

            List<long> methodHeaderIds = new();
            if (testMethodIds.Count > 0)
            {
                methodHeaderIds = await (
                    from m in _context.SpecificationLineTestMethods.AsNoTracking()
                    join sl in _context.SpecificationLines.AsNoTracking() on m.SpecificationLineID equals sl.ID
                    join sg in _context.SpecificationGrades.AsNoTracking() on sl.SpecificationGradeID equals sg.ID
                    where m.TestMethodSpecificationID.HasValue && testMethodIds.Contains(m.TestMethodSpecificationID.Value)
                    select sg.SpecificationHeaderID
                ).Distinct().ToListAsync();
            }

            // 3. Fallback search in SpecificationLines (only if no test method mapping was found)
            // Searching 70k unindexed text lines takes seconds; only do it as a targeted fallback
            // when no structured test methods matched and the search term has a 4+ char alphanumeric code.
            List<long> lineHeaderIds = new();
            bool hasDigit = trimmed.Any(char.IsDigit);
            if (methodHeaderIds.Count == 0 && trimmed.Length >= 4 && hasDigit)
            {
                lineHeaderIds = await (
                    from sl in _context.SpecificationLines.AsNoTracking()
                    join sg in _context.SpecificationGrades.AsNoTracking() on sl.SpecificationGradeID equals sg.ID
                    where (sl.TestCondition != null && sl.TestCondition.Contains(trimmed))
                       || (sl.Notes != null && sl.Notes.Contains(trimmed))
                       || (sl.TestNote != null && sl.TestNote.Contains(trimmed))
                    select sg.SpecificationHeaderID
                ).Distinct().ToListAsync();
            }

            return gradeHeaderIds
                .Concat(methodHeaderIds)
                .Concat(lineHeaderIds)
                .Distinct()
                .ToList();
        }

        /// <summary>
        /// Standalone pre-fetch of SpecificationHeader IDs matched by Test Method standards/titles (e.g. "1608", "IS 1608").
        /// Used by Grade Dropdown to return all grades under specifications that cite the test method.
        /// </summary>
        private async Task<List<long>> GetMatchedHeaderIdsFromTestMethods(string searchTerm)
        {
            if (string.IsNullOrWhiteSpace(searchTerm)) return new List<long>();
            var trimmed = searchTerm.Trim();

            var testMethodIds = await _context.TestMethodSpecifications
                .AsNoTracking()
                .Where(tms => (tms.TestMethodStandard != null && tms.TestMethodStandard.Contains(trimmed))
                           || (tms.DisplayTitle != null && tms.DisplayTitle.Contains(trimmed))
                           || (tms.Name != null && tms.Name.Contains(trimmed)))
                .Select(tms => tms.ID)
                .ToListAsync();

            List<long> methodHeaderIds = new();
            if (testMethodIds.Count > 0)
            {
                methodHeaderIds = await (
                    from m in _context.SpecificationLineTestMethods.AsNoTracking()
                    join sl in _context.SpecificationLines.AsNoTracking() on m.SpecificationLineID equals sl.ID
                    join sg in _context.SpecificationGrades.AsNoTracking() on sl.SpecificationGradeID equals sg.ID
                    where m.TestMethodSpecificationID.HasValue && testMethodIds.Contains(m.TestMethodSpecificationID.Value)
                    select sg.SpecificationHeaderID
                ).Distinct().ToListAsync();
            }

            List<long> lineHeaderIds = new();
            bool hasDigit = trimmed.Any(char.IsDigit);
            if (methodHeaderIds.Count == 0 && trimmed.Length >= 4 && hasDigit)
            {
                lineHeaderIds = await (
                    from sl in _context.SpecificationLines.AsNoTracking()
                    join sg in _context.SpecificationGrades.AsNoTracking() on sl.SpecificationGradeID equals sg.ID
                    where (sl.TestCondition != null && sl.TestCondition.Contains(trimmed))
                       || (sl.Notes != null && sl.Notes.Contains(trimmed))
                       || (sl.TestNote != null && sl.TestNote.Contains(trimmed))
                    select sg.SpecificationHeaderID
                ).Distinct().ToListAsync();
            }

            return methodHeaderIds.Concat(lineHeaderIds).Distinct().ToList();
        }

        public async Task<PagedResponse<object>> GetAllSpecificationHeaders(PageFilter filter)
        {
            var baseQuery = _context.SpecificationHeaders
                .Where(c => c.IsActive && c.IsCustom == false);

            if (!string.IsNullOrWhiteSpace(filter.searchTerm))
            {
                var trimmed = filter.searchTerm.Trim();
                var matchedChildHeaderIds = await GetMatchedHeaderIdsFromRelatedEntities(trimmed);

                var headerQuery = _context.SpecificationHeaders
                    .AsNoTracking()
                    .Where(c => c.IsActive && c.IsCustom == false);

                var tokens = trimmed.Split(new[] { ' ', '-', '/', ',', ':', ';' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                if (tokens.Length <= 1)
                {
                    headerQuery = headerQuery.Where(c =>
                        (c.Standard != null && c.Standard.Contains(trimmed))
                        || (c.Part != null && c.Part.Contains(trimmed))
                        || (c.StandardYear != null && c.StandardYear.Contains(trimmed))
                        || (c.AliasName != null && c.AliasName.Contains(trimmed))
                        || (c.DisplayTitle != null && c.DisplayTitle.Contains(trimmed))
                        || (c.SpecificationNo != null && c.SpecificationNo.Contains(trimmed))
                        || (c.Title != null && c.Title.Contains(trimmed))
                        || (c.StandardOrganization != null && c.StandardOrganization.Name.Contains(trimmed))
                    );
                }
                else
                {
                    foreach (var token in tokens)
                    {
                        var t = token;
                        headerQuery = headerQuery.Where(c =>
                            (c.Standard != null && c.Standard.Contains(t))
                            || (c.Part != null && c.Part.Contains(t))
                            || (c.StandardYear != null && c.StandardYear.Contains(t))
                            || (c.AliasName != null && c.AliasName.Contains(t))
                            || (c.DisplayTitle != null && c.DisplayTitle.Contains(t))
                            || (c.SpecificationNo != null && c.SpecificationNo.Contains(t))
                            || (c.Title != null && c.Title.Contains(t))
                            || (c.StandardOrganization != null && c.StandardOrganization.Name.Contains(t))
                        );
                    }
                }

                var matchedDirectHeaderIds = await headerQuery.Select(c => c.ID).ToListAsync();
                var combinedHeaderIds = matchedChildHeaderIds.Union(matchedDirectHeaderIds).Distinct().ToList();

                baseQuery = baseQuery.Where(c => combinedHeaderIds.Contains(c.ID));
            }

            var _query = (from c in baseQuery

                          join so in _context.StandardOrganizationMasters
                          on c.StandardOrganizationID equals so.ID into soGroup
                          from so in soGroup.DefaultIfEmpty()

                          join empMod in _context.EmployeeMasters on c.ModifiedBy equals empMod.ID into empModGroup
                          from empMod in empModGroup.DefaultIfEmpty()

                          join empCre in _context.EmployeeMasters on c.CreatedBy equals empCre.ID into empCreGroup
                          from empCre in empCreGroup.DefaultIfEmpty()

                          select new
                          {
                              c.ID,
                              c.SpecificationNo,
                              c.Standard,
                              c.Part,
                              c.StandardOrganizationID,
                              StandardOrganizationName = so != null ? so.Name : null,
                              c.AliasName,
                              c.DisplayTitle,
                              c.StandardYear,
                              c.Version,
                              c.Title,
                              c.CreatedBy,
                              CreatedByName = empCre != null ? empCre.Name : null,
                              c.CreatedOn,
                              c.ModifiedBy,
                              ModifiedByName = empMod != null ? empMod.Name : (empCre != null ? empCre.Name : null),
                              ModifiedOn = c.ModifiedOn ?? c.CreatedOn
                          }).AsQueryable().ApplyFilters(filter.Filter);

            if (filter.SortByColumn != null)
            {
                _query = _query.OrderBy($"{filter.SortByColumn} {(filter.SortOrder == "asc" ? "ascending" : "descending")}");
            }

            return await _query.Cast<object>().ToPagedAsync(filter);
        }

        public async Task<PagedResponse<object>> GetAllCustomSpecificationHeaders(PageFilter filter)
        {
            var baseQuery = _context.SpecificationHeaders
                .Where(c => c.IsActive && c.IsCustom == true);

            if (!string.IsNullOrWhiteSpace(filter.searchTerm))
            {
                var trimmed = filter.searchTerm.Trim();
                var matchedChildHeaderIds = await GetMatchedHeaderIdsFromRelatedEntities(trimmed);

                var headerQuery = _context.SpecificationHeaders
                    .AsNoTracking()
                    .Where(c => c.IsActive && c.IsCustom == true);

                var tokens = trimmed.Split(new[] { ' ', '-', '/', ',', ':', ';' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                if (tokens.Length <= 1)
                {
                    headerQuery = headerQuery.Where(c =>
                        (c.Standard != null && c.Standard.Contains(trimmed))
                        || (c.Part != null && c.Part.Contains(trimmed))
                        || (c.StandardYear != null && c.StandardYear.Contains(trimmed))
                        || (c.AliasName != null && c.AliasName.Contains(trimmed))
                        || (c.DisplayTitle != null && c.DisplayTitle.Contains(trimmed))
                        || (c.SpecificationNo != null && c.SpecificationNo.Contains(trimmed))
                        || (c.Title != null && c.Title.Contains(trimmed))
                        || (c.StandardOrganization != null && c.StandardOrganization.Name.Contains(trimmed))
                    );
                }
                else
                {
                    foreach (var token in tokens)
                    {
                        var t = token;
                        headerQuery = headerQuery.Where(c =>
                            (c.Standard != null && c.Standard.Contains(t))
                            || (c.Part != null && c.Part.Contains(t))
                            || (c.StandardYear != null && c.StandardYear.Contains(t))
                            || (c.AliasName != null && c.AliasName.Contains(t))
                            || (c.DisplayTitle != null && c.DisplayTitle.Contains(t))
                            || (c.SpecificationNo != null && c.SpecificationNo.Contains(t))
                            || (c.Title != null && c.Title.Contains(t))
                            || (c.StandardOrganization != null && c.StandardOrganization.Name.Contains(t))
                        );
                    }
                }

                var matchedDirectHeaderIds = await headerQuery.Select(c => c.ID).ToListAsync();
                var combinedHeaderIds = matchedChildHeaderIds.Union(matchedDirectHeaderIds).Distinct().ToList();

                baseQuery = baseQuery.Where(c => combinedHeaderIds.Contains(c.ID));
            }

            var _query = (from c in baseQuery
                          join so in _context.StandardOrganizationMasters
                          on c.StandardOrganizationID equals so.ID into soGroup
                          from so in soGroup.DefaultIfEmpty()

                          join empMod in _context.EmployeeMasters on c.ModifiedBy equals empMod.ID into empModGroup
                          from empMod in empModGroup.DefaultIfEmpty()

                          join empCre in _context.EmployeeMasters on c.CreatedBy equals empCre.ID into empCreGroup
                          from empCre in empCreGroup.DefaultIfEmpty()

                          select new
                          {
                              c.ID,
                              c.SpecificationNo,
                              c.Standard,
                              c.Part,
                              c.StandardOrganizationID,
                              StandardOrganizationName = so != null ? so.Name : null,
                              c.AliasName,
                              c.DisplayTitle,
                              c.StandardYear,
                              c.Version,
                              c.Title,
                              c.CreatedBy,
                              CreatedByName = empCre != null ? empCre.Name : null,
                              c.CreatedOn,
                              c.ModifiedBy,
                              ModifiedByName = empMod != null ? empMod.Name : (empCre != null ? empCre.Name : null),
                              ModifiedOn = c.ModifiedOn ?? c.CreatedOn
                          }).AsQueryable().ApplyFilters(filter.Filter);

            if (filter.SortByColumn != null)
            {
                _query = _query.OrderBy($"{filter.SortByColumn} {(filter.SortOrder == "asc" ? "ascending" : "descending")}");
            }

            return await _query.Cast<object>().ToPagedAsync(filter);
        }


        public async Task<List<DropdwonSelector>> GetSpecificationHeaderDropdown(string? searchTerm, int pageNo = 0, int pageSize = 20)
        {
            if (pageNo < 0) pageNo = 0;

            // 2-Tier Hierarchy Query: StandardOrganization (Level 0) -> SpecificationHeader (Level 1 Leaf)
            var query = from a in _context.SpecificationHeaders
                        join so in _context.StandardOrganizationMasters on a.StandardOrganizationID equals so.ID into soGroup
                        from so in soGroup.DefaultIfEmpty()
                        where a.IsActive
                        select new
                        {
                            SpecHeaderID = a.ID,
                            SpecAliasName = a.AliasName,
                            SpecNo = a.SpecificationNo,
                            SpecDisplayTitle = a.DisplayTitle,
                            StandardOrgID = so != null ? so.ID : 0,
                            StandardOrgName = so != null ? so.Name : "Other Standards"
                        };

            if (!string.IsNullOrWhiteSpace(searchTerm))
            {
                var trimmed = searchTerm.Trim();
                bool isExactId = FilterHelper.IsExactIdSearch(trimmed, out long exactId);
                var matchedChildHeaderIds = await GetMatchedHeaderIdsFromRelatedEntities(trimmed);

                var tokens = trimmed.Split(new[] { ' ', '-', '/', ',', ':', ';' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                if (tokens.Length <= 1)
                {
                    query = query.Where(x => (x.SpecAliasName != null && x.SpecAliasName.Contains(trimmed))
                                          || (x.SpecNo != null && x.SpecNo.Contains(trimmed))
                                          || (x.SpecDisplayTitle != null && x.SpecDisplayTitle.Contains(trimmed))
                                          || (x.StandardOrgName != null && x.StandardOrgName.Contains(trimmed))
                                          || (matchedChildHeaderIds.Count > 0 && matchedChildHeaderIds.Contains(x.SpecHeaderID))
                                          || (isExactId && x.SpecHeaderID == exactId));
                }
                else
                {
                    foreach (var token in tokens)
                    {
                        var t = token;
                        query = query.Where(x => (x.SpecAliasName != null && x.SpecAliasName.Contains(t))
                                              || (x.SpecNo != null && x.SpecNo.Contains(t))
                                              || (x.SpecDisplayTitle != null && x.SpecDisplayTitle.Contains(t))
                                              || (x.StandardOrgName != null && x.StandardOrgName.Contains(t))
                                              || (matchedChildHeaderIds.Count > 0 && matchedChildHeaderIds.Contains(x.SpecHeaderID))
                                              || (isExactId && x.SpecHeaderID == exactId));
                    }
                }
            }

            var rawData = await query
                .OrderBy(x => x.StandardOrgName)
                .ThenBy(x => x.SpecAliasName)
                .ToListAsync();

            var result = new List<DropdwonSelector>();

            if (rawData.Count > 0)
            {
                var orgGroups = rawData.GroupBy(x => new { x.StandardOrgID, x.StandardOrgName });

                foreach (var orgGroup in orgGroups)
                {
                    // Level 0: Standard Organization Header (Non-selectable)
                    result.Add(new DropdwonSelector
                    {
                        Id = 0,
                        Name = orgGroup.Key.StandardOrgName,
                        Level = 0,
                        Selectable = false,
                        NodeType = "Organization",
                        IsHeader = true,
                        IsChild = false,
                        AdditionalValues = new Dictionary<string, object>
                        {
                            { "standardOrgId", orgGroup.Key.StandardOrgID },
                            { "standardOrgName", orgGroup.Key.StandardOrgName }
                        }
                    });

                    // Level 1: Specification Header (Selectable Leaf)
                    foreach (var spec in orgGroup)
                    {
                        var displayTitle = !string.IsNullOrEmpty(spec.SpecDisplayTitle)
                            ? spec.SpecDisplayTitle
                            : (!string.IsNullOrEmpty(spec.SpecNo) ? $"{spec.SpecAliasName} {spec.SpecNo}" : spec.SpecAliasName);

                        result.Add(new DropdwonSelector
                        {
                            Id = spec.SpecHeaderID,
                            Name = displayTitle,
                            Level = 1,
                            Selectable = true,
                            NodeType = "SpecificationStandard",
                            ParentId = orgGroup.Key.StandardOrgID,
                            IsHeader = false,
                            IsChild = true,
                            AdditionalValues = new Dictionary<string, object>
                            {
                                { "materialSpecificationId", spec.SpecHeaderID },
                                { "specificationNo", spec.SpecNo ?? spec.SpecAliasName },
                                { "aliasName", spec.SpecAliasName },
                                { "displayTitle", displayTitle },
                                { "fullDisplayName", displayTitle },
                                { "standardOrgId", orgGroup.Key.StandardOrgID },
                                { "standardOrgName", orgGroup.Key.StandardOrgName }
                            }
                        });
                    }
                }
            }

            return result;
        }

        public async Task<List<DropdwonSelector>> GetGradeDropdown(string? searchTerm, int pageNo = 0, int pageSize = 20)
        {
            return await GetGradeDropdownMetalWise(searchTerm, pageNo, pageSize, 0);
        }

        public async Task<List<DropdwonSelector>> GetGradeDropdownMetalWise(string? searchTerm, int pageNo = 0, int pageSize = 20, long metalId = 0)
        {
            if (pageNo < 0) pageNo = 0;

            // 3-Tier Hierarchy Query: StandardOrganization (Level 0) -> SpecificationHeader (Level 1) -> SpecificationGrade (Level 2 Leaf)
            var query = from g in _context.SpecificationGrades
                        join h in _context.SpecificationHeaders on g.SpecificationHeaderID equals h.ID
                        join so in _context.StandardOrganizationMasters on h.StandardOrganizationID equals so.ID into soGroup
                        from so in soGroup.DefaultIfEmpty()
                        join mc in _context.MetalClassificationMasters on g.MetalClassificationID equals mc.ID into mcGroup
                        from mc in mcGroup.DefaultIfEmpty()
                        where h.IsActive
                        select new
                        {
                            GradeID = g.ID,
                            GradeName = g.Grade,
                            UNSSteelNumber = g.UNSSteelNumber,
                            MetalClassificationID = g.MetalClassificationID,
                            MetalClassificationName = mc != null ? mc.Name : null,
                            SpecHeaderID = h.ID,
                            SpecAliasName = h.AliasName,
                            SpecNo = h.SpecificationNo,
                            SpecDisplayTitle = h.DisplayTitle,
                            StandardOrgID = so != null ? so.ID : 0,
                            StandardOrgName = so != null ? so.Name : "Other Standards"
                        };

            if (!string.IsNullOrWhiteSpace(searchTerm))
            {
                var trimmed = searchTerm.Trim();
                bool isExactId = FilterHelper.IsExactIdSearch(trimmed, out long exactId);
                var specHeaderIdsFromTestMethods = await GetMatchedHeaderIdsFromTestMethods(trimmed);

                var tokens = trimmed.Split(new[] { ' ', '-', '/', ',', ':', ';' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                if (tokens.Length <= 1)
                {
                    query = query.Where(x => (x.GradeName != null && x.GradeName.Contains(trimmed))
                                          || (x.UNSSteelNumber != null && x.UNSSteelNumber.Contains(trimmed))
                                          || (x.SpecAliasName != null && x.SpecAliasName.Contains(trimmed))
                                          || (x.SpecNo != null && x.SpecNo.Contains(trimmed))
                                          || (x.SpecDisplayTitle != null && x.SpecDisplayTitle.Contains(trimmed))
                                          || (x.StandardOrgName != null && x.StandardOrgName.Contains(trimmed))
                                          || (specHeaderIdsFromTestMethods.Count > 0 && specHeaderIdsFromTestMethods.Contains(x.SpecHeaderID))
                                          || (isExactId && x.GradeID == exactId));
                }
                else
                {
                    foreach (var token in tokens)
                    {
                        var t = token;
                        query = query.Where(x => (x.GradeName != null && x.GradeName.Contains(t))
                                              || (x.UNSSteelNumber != null && x.UNSSteelNumber.Contains(t))
                                              || (x.SpecAliasName != null && x.SpecAliasName.Contains(t))
                                              || (x.SpecNo != null && x.SpecNo.Contains(t))
                                              || (x.SpecDisplayTitle != null && x.SpecDisplayTitle.Contains(t))
                                              || (x.StandardOrgName != null && x.StandardOrgName.Contains(t))
                                              || (specHeaderIdsFromTestMethods.Count > 0 && specHeaderIdsFromTestMethods.Contains(x.SpecHeaderID))
                                              || (isExactId && x.GradeID == exactId));
                    }
                }
            }

            var rawData = await query
                .OrderBy(x => metalId > 0 ? (x.MetalClassificationID == metalId ? 0 : 1) : 0)
                .ThenBy(x => x.StandardOrgName)
                .ThenBy(x => x.SpecAliasName)
                .ThenBy(x => x.GradeName)
                .ToListAsync();

            var result = new List<DropdwonSelector>();

            if (rawData.Count > 0)
            {
                // Group by Standard Organization (Level 0)
                var orgGroups = rawData.GroupBy(x => new { x.StandardOrgID, x.StandardOrgName });

                foreach (var orgGroup in orgGroups)
                {
                    // 1. Level 0: Standard Organization Header (Non-selectable)
                    result.Add(new DropdwonSelector
                    {
                        Id = 0,
                        Name = orgGroup.Key.StandardOrgName,
                        Level = 0,
                        Selectable = false,
                        NodeType = "Organization",
                        IsHeader = true,
                        IsChild = false,
                        AdditionalValues = new Dictionary<string, object>
                        {
                            { "standardOrgId", orgGroup.Key.StandardOrgID },
                            { "standardOrgName", orgGroup.Key.StandardOrgName }
                        }
                    });

                    // 2. Level 1: Specification Standard Intermediate Header (Non-selectable)
                    var specGroups = orgGroup.GroupBy(x => new
                    {
                        x.SpecHeaderID,
                        x.SpecAliasName,
                        x.SpecNo,
                        DisplayTitle = !string.IsNullOrEmpty(x.SpecDisplayTitle)
                            ? x.SpecDisplayTitle
                            : (!string.IsNullOrEmpty(x.SpecNo) ? $"{x.SpecAliasName} {x.SpecNo}" : x.SpecAliasName)
                    });

                    foreach (var specGroup in specGroups)
                    {
                        result.Add(new DropdwonSelector
                        {
                            Id = 0,
                            Name = specGroup.Key.DisplayTitle,
                            Level = 1,
                            Selectable = false,
                            NodeType = "SpecificationStandard",
                            ParentId = orgGroup.Key.StandardOrgID,
                            IsHeader = true,
                            IsChild = true,
                            AdditionalValues = new Dictionary<string, object>
                            {
                                { "standardOrgId", orgGroup.Key.StandardOrgID },
                                { "materialSpecificationId", specGroup.Key.SpecHeaderID },
                                { "specificationNo", specGroup.Key.SpecNo ?? specGroup.Key.SpecAliasName },
                                { "name", specGroup.Key.SpecAliasName },
                                { "displayTitle", specGroup.Key.DisplayTitle }
                            }
                        });

                        // 3. Level 2: Specification Grade Leaf (Selectable)
                        foreach (var g in specGroup)
                        {
                            var fullDisplayName = $"{specGroup.Key.DisplayTitle} - {g.GradeName}";
                            result.Add(new DropdwonSelector
                            {
                                Id = g.GradeID,
                                Name = g.GradeName,
                                Level = 2,
                                Selectable = true,
                                NodeType = "Grade",
                                ParentId = specGroup.Key.SpecHeaderID,
                                IsHeader = false,
                                IsChild = true,
                                AdditionalValues = new Dictionary<string, object>
                                {
                                    { "materialSpecificationId", specGroup.Key.SpecHeaderID },
                                    { "materialSpecificationName", specGroup.Key.SpecAliasName },
                                    { "specificationNo", specGroup.Key.SpecNo ?? specGroup.Key.SpecAliasName },
                                    { "displayTitle", specGroup.Key.DisplayTitle },
                                    { "fullDisplayName", fullDisplayName },
                                    { "standardOrgId", orgGroup.Key.StandardOrgID },
                                    { "standardOrgName", orgGroup.Key.StandardOrgName },
                                    { "gradeId", g.GradeID },
                                    { "gradeName", g.GradeName },
                                    { "metalClassificationId", g.MetalClassificationID ?? 0 },
                                    { "metalClassificationName", g.MetalClassificationName ?? "" }
                                }
                            });
                        }
                    }
                }
            }

            return result;
        }

        // Uniqueness is (AliasName + Version) so the same spec can exist across versions.
        public async Task<bool> ExistsByName(string name)
        {
            return await _context.SpecificationHeaders.AnyAsync(x => x.AliasName == name && x.IsActive);
        }

        public async Task<bool> ExistsByNameAndNotId(string name, long Id)
        {
            return await _context.SpecificationHeaders.AnyAsync(x => x.AliasName == name && x.ID != Id && x.IsActive);
        }

        public async Task<bool> ExistsByNameAndVersion(string name, string? version, long excludeId = 0)
        {
            return await _context.SpecificationHeaders.AnyAsync(x =>
                x.AliasName == name
                && ((x.Version ?? "") == (version ?? ""))
                && x.ID != excludeId
                && x.IsActive);
        }

        public async Task<List<DropdwonSelector>> GetDefaultStandardForSpecification(long gradeId)
        {
            var query = from grade in _context.SpecificationGrades
                        join spec in _context.SpecificationHeaders
                            on grade.SpecificationHeaderID equals spec.ID
                        join std in _context.StandardOrganizationMasters
                            on spec.StandardOrganizationID equals std.ID
                        where grade.ID == gradeId
                              && spec.IsActive
                              && spec.CompanyCode == loggedInUser.CompanyCode
                        select new DropdwonSelector
                        {
                            Id = std.ID,   
                            Name = std.Name  
                        };

            return await query.ToListAsync();

        }
        public async Task<List<DropdwonSelector>> GetTestMethodsForSpecifications(long gradeId1, long gradeId2 = 0)
        {
            var gradeIds = new List<long> { gradeId1 };
            if (gradeId2 != 0)
            {
                gradeIds.Add(gradeId2);
            }

            var query = from sub in _context.Set<LaboratoryTestSubGroupSpecification>()
                        join test in _context.LaboratoryTests on sub.SubGroup!.LaboratoryTestID equals test.ID
                        where sub.SpecificationGradeID.HasValue && gradeIds.Contains(sub.SpecificationGradeID.Value)
                              && test.IsActive
                        select new DropdwonSelector
                        {
                            Id = test.ID,
                            Name = test.Name
                        };

            var data = await query.ToListAsync();
            return data.GroupBy(x => x.Id).Select(g => g.First()).ToList();
        }
        public async Task<List<ChemicalElementDto>> GetChemicalElementsBySpecificationsAsync(long spec1Id = 0, long spec2Id = 0)
        {
            var gradeIds = new List<long>();
            if (spec1Id > 0) gradeIds.Add(spec1Id);
            if (spec2Id > 0 && spec2Id != spec1Id) gradeIds.Add(spec2Id);

            if (!gradeIds.Any())
                return new List<ChemicalElementDto>();

            var chemicalLines = await _context.SpecificationLines
                .Where(l => l.SpecificationGradeID.HasValue && gradeIds.Contains(l.SpecificationGradeID.Value) && l.Type.ToLower() == "chemical")
                .Select(l => new ChemicalElementDto
                {
                    SpecificationLineID = l.ID,
                    ParameterID = l.ParameterID,
                    ParameterName = l.Parameter != null ? l.Parameter.Name : null,
                    MinValue = l.MinValue,
                    MaxValue = l.MaxValue,
                    ParameterUnitID = l.ParameterUnitID,
                    ParameterUnit = l.ParameterUnit != null ? l.ParameterUnit.Name : null
                })
                .Distinct()
                .ToListAsync();

            // Deduplicate by parameterID
            var unique = chemicalLines
                .GroupBy(x => x.ParameterID)
                .Select(g => g.First())
                .ToList();

            return unique;
        }

    }
}
