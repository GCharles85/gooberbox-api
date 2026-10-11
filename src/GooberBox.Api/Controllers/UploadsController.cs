using Amazon.S3;
using Amazon.S3.Model;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace GooberBox.Api.Controllers;

// GET /uploads — the S3 keys under uploads/ (ports interpolation/list_uploads.php). Needs s3:ListBucket.
[ApiController]
[Route("uploads")]
[Authorize]
public class UploadsController(IAmazonS3 s3, IConfiguration config) : ControllerBase
{
    private string Bucket => config["S3:Bucket"] ?? "gooberbucketgc6788test";

    [HttpGet]
    public async Task<IActionResult> List(CancellationToken ct)
    {
        try
        {
            var resp = await s3.ListObjectsV2Async(new ListObjectsV2Request { BucketName = Bucket, Prefix = "uploads/" }, ct);
            return Ok(resp.S3Objects?.Select(o => o.Key) ?? []);
        }
        catch (AmazonS3Exception e)
        {
            return StatusCode(502, new { error = "Could not list uploads", detail = e.Message });
        }
    }
}
