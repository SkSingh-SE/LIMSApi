using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace LIMSApi.Models;

public partial class SpecificationGrade
{
    [Key]
    public long ID { get; set; }
    public long SpecificationHeaderID { get; set; }
    [StringLength(100),Required]
    public required string Grade { get; set; }
    public bool? IsUNS { get; set; }

    public string? UNSSteelNumber { get; set; }

    // MS-B: per-grade values for the header's enabled identifiers. JSON object { key: value }.
    public string? IdentifierValuesJson { get; set; }

    public long? MetalClassificationID { get; set; }
    [ForeignKey("MetalClassificationID")]
    public virtual MetalClassificationMaster? MetalClassification { get; set; }

    public virtual ICollection<SpecificationLine> SpecificationLines { get; set; } = new List<SpecificationLine>();

    /// <summary>
    /// Lazy-load flag (not stored). False when the client never loaded this grade's lines
    /// (details-summary endpoint); ModifySpecificationHeader then leaves the grade's lines untouched.
    /// Defaults to true so full payloads (create, clone, custom form) behave as before.
    /// </summary>
    [NotMapped]
    public bool LinesLoaded { get; set; } = true;

    /// <summary>Number of saved specification lines (filled only by the details-summary endpoint).</summary>
    [NotMapped]
    public int LineCount { get; set; }

}