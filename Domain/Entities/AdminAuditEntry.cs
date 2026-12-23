using System.ComponentModel.DataAnnotations;

namespace evalflow_backend_api.Domain.Entities;

/// <summary>
/// Something changed from Vexxen Administrator (contract §15.3): who, when, what and how it ended. It's written before
/// running the change. No foreign keys: the entry outlives what was changed or deleted.
/// </summary>
public class AdminAuditEntry
{
    public int Id { get; set; }

    public DateTime At { get; set; } = DateTime.UtcNow;

    [MaxLength(64)]
    public required string Sub { get; set; }

    [MaxLength(254)]
    public string? Email { get; set; }

    [MaxLength(100)]
    public required string RequestId { get; set; }

    /// <summary>create, update, action or delete.</summary>
    [MaxLength(10)]
    public required string Operation { get; set; }

    [MaxLength(40)]
    public required string Resource { get; set; }

    [MaxLength(40)]
    public string? RecordId { get; set; }

    /// <summary>pending (never got to know how it ended), ok or failed.</summary>
    [MaxLength(10)]
    public required string Outcome { get; set; }

    /// <summary>What was sent, as JSON. No secrets.</summary>
    public string? Detail { get; set; }
}
