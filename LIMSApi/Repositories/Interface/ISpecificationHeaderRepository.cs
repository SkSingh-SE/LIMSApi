using LIMSApi.Dtos;
using LIMSApi.Models;

namespace LIMSApi.Repositories.Interface
{
    public interface ISpecificationHeaderRepository
    {
        Task AddSpecificationHeader(SpecificationHeader model);
        Task UpdateSpecificationHeader(SpecificationHeader model);
        Task DeleteSpecificationHeader(long id);
        Task<SpecificationHeader> GetSpecificationHeaderById(long id);
        Task<PagedResponse<object>> GetAllSpecificationHeaders(PageFilter filter);
        Task<PagedResponse<object>> GetAllCustomSpecificationHeaders(PageFilter filter);

        Task<List<DropdwonSelector>> GetSpecificationHeaderDropdown(string? searchTerm, int pageNo, int pageSize);
        Task<List<DropdwonSelector>> GetGradeDropdown(string? searchTerm, int pageNo, int pageSize);
        Task<List<DropdwonSelector>> GetGradeDropdownMetalWise(string? searchTerm, int pageNo, int pageSize, long metalId);
        Task<bool> ExistsByName(string name);
        Task<bool> ExistsByNameAndNotId(string name, long id);
        Task<bool> ExistsByNameAndVersion(string name, string? version, long excludeId = 0);
        Task<List<DropdwonSelector>> GetDefaultStandardForSpecification(long gradeId);
        Task<List<DropdwonSelector>> GetTestMethodsForSpecifications(long gradeId1, long gradeId2 = 0);
        Task<List<ChemicalElementDto>> GetChemicalElementsBySpecificationsAsync(long gradeId1 = 0, long gradeId2 = 0);
        Task<List<DropdwonSelector>> GetLineLaboratoryTestDropdown(string? searchTerm, int pageNo, int pageSize, bool chemical);
        Task<List<DropdwonSelector>> GetLineTestMethodDropdown(string? searchTerm, int pageNo, int pageSize);
    }
}
