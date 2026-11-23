using System.Globalization;
using LIMSApi.Dtos;
using LIMSApi.Models;

namespace LIMSApi.Helpers
{
    /// <summary>
    /// Turns the specification conditions saved on a TestResultHeader (result-entry left rail)
    /// into label/value pairs for the certificate and raw data sheet.
    /// Navigation properties (SpecDimensionalFactor + ParameterUnit, SpecHeatTreatment,
    /// SpecProductCondition1/2, SpecProductSize, SpecSpecimenOrientation) must be loaded by the caller.
    /// </summary>
    public static class SpecConditionsFormatter
    {
        public static List<ReportDataCondition> Build(TestResultHeader h)
        {
            var list = new List<ReportDataCondition>();
            if (h == null) return list;

            void Add(string label, string? value)
            {
                if (!string.IsNullOrWhiteSpace(value))
                    list.Add(new ReportDataCondition { Label = label, Value = value.Trim() });
            }

            // Dimensional Factor + limit band, e.g. "Thickness > 16 ≤ 40 mm"
            if (h.SpecDimensionalFactor != null)
            {
                var parts = new List<string> { h.SpecDimensionalFactor.Name };
                if (!string.IsNullOrWhiteSpace(h.SpecDimLowerSymbol) && h.SpecDimLowerValue.HasValue)
                    parts.Add($"{h.SpecDimLowerSymbol} {Num(h.SpecDimLowerValue.Value)}");
                if (!string.IsNullOrWhiteSpace(h.SpecDimUpperSymbol) && h.SpecDimUpperValue.HasValue)
                    parts.Add($"{h.SpecDimUpperSymbol} {Num(h.SpecDimUpperValue.Value)}");
                var unit = h.SpecDimensionalFactor.ParameterUnit?.Name;
                if (!string.IsNullOrWhiteSpace(unit)) parts.Add(unit);
                Add("Dimensional Factor", string.Join(" ", parts));
            }

            Add("Heat Treatment", h.SpecHeatTreatment?.Name);

            // Product Condition is chosen as a pair, e.g. "As-Rolled + Descaled"
            var pc = new[] { h.SpecProductCondition1?.Name, h.SpecProductCondition2?.Name }
                .Where(n => !string.IsNullOrWhiteSpace(n));
            Add("Product Condition", string.Join(" + ", pc));

            Add("Test Condition", h.SpecTestCondition);
            Add("Product Size", h.SpecProductSize?.DisplayName);
            Add("Specimen Orientation", h.SpecSpecimenOrientation?.Name);

            return list;
        }

        private static string Num(decimal v) => v.ToString("0.####", CultureInfo.InvariantCulture);
    }
}
