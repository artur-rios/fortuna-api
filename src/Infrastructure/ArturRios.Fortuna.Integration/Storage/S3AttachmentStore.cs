using System.Net;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using ArturRios.Fortuna.Shared.Attachments;

namespace ArturRios.Fortuna.Integration.Storage;

public sealed class S3AttachmentStore(IAmazonS3 client, string bucket) : IAttachmentStore
{
    private const int MaximumDeleteBatch = 1000;

    public async Task WriteAsync(string key, Stream content, CancellationToken cancellationToken)
    {
        Validate(key);
        await client.PutObjectAsync(new PutObjectRequest
        {
            BucketName = bucket,
            Key = key,
            InputStream = content,
            AutoCloseStream = false
        }, cancellationToken);
    }

    public async Task<AttachmentReadResult> OpenReadAsync(string key, CancellationToken cancellationToken)
    {
        Validate(key);
        try
        {
            using var response = await client.GetObjectAsync(bucket, key, cancellationToken);
            var copy = new MemoryStream();
            await response.ResponseStream.CopyToAsync(copy, cancellationToken);
            copy.Position = 0;

            return AttachmentReadResult.Found(copy);
        }
        catch (AmazonS3Exception exception) when (
            exception.StatusCode == HttpStatusCode.NotFound ||
            string.Equals(exception.ErrorCode, "NoSuchKey", StringComparison.Ordinal))
        {
            return AttachmentReadResult.NotFound;
        }
        catch (Exception exception) when (exception is AmazonServiceException or HttpRequestException or IOException)
        {
            return AttachmentReadResult.Unavailable;
        }
    }

    public async Task DeleteAsync(string key, CancellationToken cancellationToken)
    {
        Validate(key);
        await client.DeleteObjectAsync(bucket, key, cancellationToken);
    }

    // S3 lists at most 1000 keys a page and deletes at most 1000 a request: each page is deleted as it is read.
    public async Task DeleteByPrefixAsync(string prefix, CancellationToken cancellationToken)
    {
        Validate(prefix);
        string? continuation = null;
        do
        {
            var page = await client.ListObjectsV2Async(new ListObjectsV2Request
            {
                BucketName = bucket,
                Prefix = prefix,
                ContinuationToken = continuation
            }, cancellationToken);
            var keys = (page.S3Objects ?? []).Select(item => item.Key).ToList();
            foreach (var batch in keys.Chunk(MaximumDeleteBatch))
            {
                var response = await client.DeleteObjectsAsync(new DeleteObjectsRequest
                {
                    BucketName = bucket,
                    Objects = batch.Select(key => new KeyVersion { Key = key }).ToList(),
                    Quiet = true
                }, cancellationToken);
                if (response.DeleteErrors is { Count: > 0 } errors)
                {
                    throw new IOException(
                        $"Deleting {errors.Count} stored objects failed, among them {errors[0].Key}: {errors[0].Code}.");
                }
            }

            continuation = page.IsTruncated == true ? page.NextContinuationToken : null;
        }
        while (continuation is not null);
    }

    public async Task<bool> IsHealthyAsync(CancellationToken cancellationToken)
    {
        try
        {
            await client.HeadBucketAsync(new HeadBucketRequest { BucketName = bucket }, cancellationToken);

            return true;
        }
        catch (Exception exception) when (exception is AmazonServiceException or HttpRequestException)
        {
            return false;
        }
    }

    // HeadBucket already changes nothing.
    public Task<bool> IsReachableAsync(CancellationToken cancellationToken) => IsHealthyAsync(cancellationToken);

    private static void Validate(string key)
    {
        if (string.IsNullOrWhiteSpace(key) || key.StartsWith('/') || key.Contains("..", StringComparison.Ordinal))
        {
            throw new ArgumentException("An attachment key must be a safe relative key.", nameof(key));
        }
    }
}
