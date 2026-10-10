using Amazon.S3;
using Amazon.S3.Model;
using Microsoft.AspNetCore.Mvc;

namespace GooberBox.Api.Controllers;

// Serves generated videos by redirecting to a short-lived presigned S3 URL — S3 then streams
// the bytes with native HTTP range support (needed for <video> seeking/audio). Replaces the
// legacy stream_video.php / download_video.php. Anonymous, like the public community feed.
[ApiController]
[Route("videos")]
public class VideoController(IAmazonS3 s3, IConfiguration config) : ControllerBase
{
    private string Bucket => config["S3:Bucket"] ?? "gooberbucketgc6788test";

    // GET /videos/stream?path=uploads/....mp4
    [HttpGet("stream")]
    public IActionResult Stream([FromQuery] string? path) => Presign(path, download: false);

    // GET /videos/download?path=uploads/....mp4
    [HttpGet("download")]
    public IActionResult Download([FromQuery] string? path) => Presign(path, download: true);

    private IActionResult Presign(string? path, bool download)
    {
        var key = (path ?? "").TrimStart('/');
        // Only serve generated videos, never other objects in the bucket.
        if (key.Length == 0 || !key.StartsWith("uploads/") || key.Contains(".."))
            return NotFound("Video not found");

        var req = new GetPreSignedUrlRequest
        {
            BucketName = Bucket,
            Key = key,
            Verb = HttpVerb.GET,
            Expires = DateTime.UtcNow.AddMinutes(20),
        };
        if (download)
            req.ResponseHeaderOverrides.ContentDisposition = $"attachment; filename=\"{Path.GetFileName(key)}\"";
        else
            req.ResponseHeaderOverrides.ContentType = "video/mp4";

        return Redirect(s3.GetPreSignedURL(req));
    }
}
