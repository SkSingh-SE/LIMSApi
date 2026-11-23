using System;
using System.Collections.Generic;
using System.Text.Json;

namespace LIMSApi.Helpers
{
    public class ExecutionExtraData
    {
        public bool DecisionRuleApplicable { get; set; }
        public string? ResolvedStatement { get; set; }
        public string? ResolvedDecisionRule { get; set; }
        public Dictionary<string, string> Narratives { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, string> ConditionValues { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, Dictionary<string, string>> CustomCells { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    }

    public class ExtractedReportData
    {
        public string? StatementOfConformity { get; set; }
        public string? DecisionRuleText { get; set; }
        public string? TitleSuffix { get; set; }
        public List<(string Label, string Text)> Notes { get; set; } = new();
        public List<(string Name, string Value)> Conditions { get; set; } = new();
    }

    public static class ExecutionExtraReader
    {
        /// <summary>
        /// Reads ExecutionExtraJson payload safely using System.Text.Json.
        /// Never throws an exception; invalid or null JSON returns an empty ExecutionExtraData instance.
        /// </summary>
        public static ExecutionExtraData Read(string? json)
        {
            var result = new ExecutionExtraData();
            if (string.IsNullOrWhiteSpace(json))
                return result;

            try
            {
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                    return result;

                // 1. Decision rule
                if (root.TryGetProperty("decisionRule", out var dr) && dr.ValueKind == JsonValueKind.Object)
                {
                    if (dr.TryGetProperty("applicable", out var appProp))
                    {
                        if (appProp.ValueKind == JsonValueKind.True || appProp.ValueKind == JsonValueKind.False)
                            result.DecisionRuleApplicable = appProp.GetBoolean();
                        else if (appProp.ValueKind == JsonValueKind.String && bool.TryParse(appProp.GetString(), out var b))
                            result.DecisionRuleApplicable = b;
                    }

                    if (dr.TryGetProperty("resolvedStatement", out var stmt) && stmt.ValueKind == JsonValueKind.String)
                        result.ResolvedStatement = stmt.GetString();

                    if (dr.TryGetProperty("resolvedDecisionRule", out var rdr) && rdr.ValueKind == JsonValueKind.String)
                        result.ResolvedDecisionRule = rdr.GetString();
                }

                // 2. Narratives
                if (root.TryGetProperty("narratives", out var narr) && narr.ValueKind == JsonValueKind.Object)
                {
                    foreach (var prop in narr.EnumerateObject())
                    {
                        if (prop.Value.ValueKind == JsonValueKind.String)
                            result.Narratives[prop.Name] = prop.Value.GetString() ?? string.Empty;
                        else if (prop.Value.ValueKind != JsonValueKind.Null && prop.Value.ValueKind != JsonValueKind.Undefined)
                            result.Narratives[prop.Name] = prop.Value.ToString();
                    }
                }

                // 3. Condition values
                if (root.TryGetProperty("conditionValues", out var cond) && cond.ValueKind == JsonValueKind.Object)
                {
                    foreach (var prop in cond.EnumerateObject())
                    {
                        if (prop.Value.ValueKind == JsonValueKind.String)
                            result.ConditionValues[prop.Name] = prop.Value.GetString() ?? string.Empty;
                        else if (prop.Value.ValueKind != JsonValueKind.Null && prop.Value.ValueKind != JsonValueKind.Undefined)
                            result.ConditionValues[prop.Name] = prop.Value.ToString();
                    }
                }

                // 4. Custom cells
                if (root.TryGetProperty("customCells", out var cc) && cc.ValueKind == JsonValueKind.Object)
                {
                    foreach (var secProp in cc.EnumerateObject())
                    {
                        if (secProp.Value.ValueKind == JsonValueKind.Object)
                        {
                            var cellDict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                            foreach (var cellProp in secProp.Value.EnumerateObject())
                            {
                                if (cellProp.Value.ValueKind == JsonValueKind.String)
                                    cellDict[cellProp.Name] = cellProp.Value.GetString() ?? string.Empty;
                                else if (cellProp.Value.ValueKind != JsonValueKind.Null && cellProp.Value.ValueKind != JsonValueKind.Undefined)
                                    cellDict[cellProp.Name] = cellProp.Value.ToString();
                            }
                            result.CustomCells[secProp.Name] = cellDict;
                        }
                    }
                }
            }
            catch
            {
                // Never throws; bad JSON returns empty result
            }

            return result;
        }

        /// <summary>
        /// Extracts reportable notes, conditions, statement of conformity, and title suffix from
        /// ExecutionExtraJson and the test's layout configuration.
        /// </summary>
        public static ExtractedReportData ExtractReportData(string? executionExtraJson, string? layoutConfigJson)
        {
            var result = new ExtractedReportData();
            var extra = Read(executionExtraJson);

            if (extra.DecisionRuleApplicable)
            {
                result.StatementOfConformity = extra.ResolvedStatement;
                result.DecisionRuleText = extra.ResolvedDecisionRule;
            }

            var sections = ParseSections(layoutConfigJson);
            if (sections.Count > 0)
            {
                int sectionIndex = 0;
                foreach (var sec in sections)
                {
                    sectionIndex++;
                    var type = GetPropertyString(sec, "type")?.ToLowerInvariant() ?? string.Empty;
                    var title = GetPropertyString(sec, "title") ?? string.Empty;
                    sec.TryGetProperty("config", out var config);

                    // Check reportable: default is true unless explicitly false
                    if (config.ValueKind == JsonValueKind.Object &&
                        config.TryGetProperty("reportable", out var repProp) &&
                        repProp.ValueKind == JsonValueKind.False)
                    {
                        continue;
                    }

                    // 1. Condition section
                    if (type == "condition" || type == "cond")
                    {
                        if (config.ValueKind == JsonValueKind.Object)
                        {
                            // Title suffix field
                            var suffixField = GetPropertyString(config, "titleSuffixField")?.Trim();
                            if (!string.IsNullOrEmpty(suffixField) &&
                                extra.ConditionValues.TryGetValue(suffixField, out var sVal) &&
                                !string.IsNullOrWhiteSpace(sVal))
                            {
                                result.TitleSuffix = sVal.Trim();
                            }

                            // Conditions list
                            if (config.TryGetProperty("fields", out var fieldsProp) && fieldsProp.ValueKind == JsonValueKind.Array)
                            {
                                foreach (var fieldElem in fieldsProp.EnumerateArray())
                                {
                                    var fieldName = fieldElem.GetString()?.Trim();
                                    if (!string.IsNullOrEmpty(fieldName) &&
                                        extra.ConditionValues.TryGetValue(fieldName, out var fVal) &&
                                        !string.IsNullOrWhiteSpace(fVal))
                                    {
                                        result.Conditions.Add((fieldName, fVal.Trim()));
                                    }
                                }
                            }
                        }
                    }
                    // 2. Narrative section
                    else if (type == "narrative" || type == "rem" || type == "remarks" || type == "note")
                    {
                        var sectionKey = GetPropertyString(config, "sectionKey")?.Trim();
                        if (string.IsNullOrEmpty(sectionKey))
                            sectionKey = $"narrative-{sectionIndex - 1}";

                        var label = GetPropertyString(config, "label")?.Trim();
                        if (string.IsNullOrEmpty(label))
                            label = !string.IsNullOrEmpty(title) ? title : "Note";

                        string? noteText = null;
                        if (!string.IsNullOrEmpty(sectionKey) && extra.Narratives.TryGetValue(sectionKey, out var val1) && !string.IsNullOrWhiteSpace(val1))
                            noteText = val1.Trim();
                        else if (!string.IsNullOrEmpty(label) && extra.Narratives.TryGetValue(label, out var val2) && !string.IsNullOrWhiteSpace(val2))
                            noteText = val2.Trim();
                        else if (config.ValueKind == JsonValueKind.Object && config.TryGetProperty("defaultText", out var dtProp) && dtProp.ValueKind == JsonValueKind.String)
                        {
                            var dt = dtProp.GetString()?.Trim();
                            if (!string.IsNullOrEmpty(dt))
                                noteText = dt;
                        }

                        if (!string.IsNullOrEmpty(noteText))
                        {
                            result.Notes.Add((label, noteText));
                        }
                    }
                    // 3. Rule section
                    else if (type == "rule" || type == "decision")
                    {
                        if (extra.DecisionRuleApplicable)
                        {
                            result.StatementOfConformity = extra.ResolvedStatement;
                            result.DecisionRuleText = extra.ResolvedDecisionRule;
                        }
                    }
                }
            }
            else
            {
                // Fallback when layoutConfigJson is empty: populate directly from extra data
                foreach (var kvp in extra.ConditionValues)
                {
                    if (!string.IsNullOrWhiteSpace(kvp.Value))
                        result.Conditions.Add((kvp.Key, kvp.Value.Trim()));
                }
                foreach (var kvp in extra.Narratives)
                {
                    if (!string.IsNullOrWhiteSpace(kvp.Value))
                        result.Notes.Add((kvp.Key, kvp.Value.Trim()));
                }
            }

            return result;
        }

        private static List<JsonElement> ParseSections(string? json)
        {
            var list = new List<JsonElement>();
            if (string.IsNullOrWhiteSpace(json)) return list;
            try
            {
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;
                if (root.ValueKind == JsonValueKind.Array)
                {
                    foreach (var elem in root.EnumerateArray())
                        list.Add(elem.Clone());
                }
                else if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("sections", out var sec) && sec.ValueKind == JsonValueKind.Array)
                {
                    foreach (var elem in sec.EnumerateArray())
                        list.Add(elem.Clone());
                }
            }
            catch
            {
            }
            return list;
        }

        private static string? GetPropertyString(JsonElement element, string propName)
        {
            if (element.ValueKind == JsonValueKind.Object &&
                element.TryGetProperty(propName, out var prop) &&
                prop.ValueKind == JsonValueKind.String)
            {
                return prop.GetString();
            }
            return null;
        }
    }
}
