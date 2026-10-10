using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace GooberBox.Api.Models;

// Maps to the existing `items` table (shared with legacy PHP). Only the columns the API
// uses are mapped; EF ignores the rest. Column casing is pinned for Linux/RDS.
[Table("items")]
public class Item
{
    [Key]
    [Column("ID")]
    public int Id { get; set; }

    [Column("Name")]
    public string Name { get; set; } = "";

    [Column("Keywords")]
    public string Keywords { get; set; } = "";

    [Column("Description")]
    public string? Description { get; set; }

    [Column("Path")]
    public string? Path { get; set; }

    [Column("likes")]
    public int Likes { get; set; }

    [Column("uploaded_by")]
    public string? UploadedBy { get; set; }

    // The public id used by the frontend (e.g. "20261002_064808"); links to user_likes.uploadId.
    [Column("uploadId")]
    public string? UploadId { get; set; }
}
