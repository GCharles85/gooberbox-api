using Amazon.S3;
using Amazon.S3.Model;
using GooberBox.Api.Data;
using GooberBox.Api.Models;

namespace GooberBox.Api.Services;

public record SavedVideo(string UploadId, string Path, int ItemId);

// Finalizes a generated mp4, uploads it to S3 (uploads/dream_video_<ts>.mp4, private), and inserts
// the items row so it shows up in the community feed. Ports the save step in dream2img_actual.php
// (the server-side half of save_video_item). Signing creds need s3:PutObject on the bucket.
public class VideoStoreService(
    IAmazonS3 s3,
    GooberBoxDbContext db,
    FfmpegService ffmpeg,
    IConfiguration config,
    ILogger<VideoStoreService> logger)
{
    private string Bucket => config["S3:Bucket"] ?? "gooberbucketgc6788test";

    public async Task<SavedVideo> SaveAsync(string mp4Path, string username, string description, CancellationToken ct = default)
    {
        var stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
        var baseName = $"dream_video_{stamp}"; // items.Name
        var uploadId = stamp;                   // feed fileId / items.uploadId
        var key = $"uploads/{baseName}.mp4";    // items.Path + S3 key

        var finalized = await ffmpeg.FinalizeAsync(mp4Path, ct);

        await using (var fileStream = File.OpenRead(finalized))
        {
            await s3.PutObjectAsync(new PutObjectRequest
            {
                BucketName = Bucket,
                Key = key,
                InputStream = fileStream,
                ContentType = "video/mp4",
                CannedACL = S3CannedACL.Private,
            }, ct);
        }
        logger.LogInformation("Uploaded {Key} to {Bucket}", key, Bucket);

        var item = new Item
        {
            Name = baseName,
            Keywords = "dream, video, generated",
            Path = key,
            Description = description,
            UploadedBy = username,
            UploadId = uploadId,
            Likes = 0,
        };
        db.Items.Add(item);
        await db.SaveChangesAsync(ct);

        return new SavedVideo(uploadId, key, item.Id);
    }
}
