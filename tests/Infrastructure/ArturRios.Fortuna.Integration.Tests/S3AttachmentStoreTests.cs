using System.Text;
using Amazon;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using ArturRios.Fortuna.Integration.Storage;
using ArturRios.Fortuna.Shared.Attachments;
using ArturRios.Util.Test.Attributes;

namespace ArturRios.Fortuna.Integration.Tests;

public sealed class S3AttachmentStoreTests
{
    [UnitFact]
    public async Task GivenAttachment_WhenWrittenReadAndDeleted_ThenRequestsUseConfiguredBucketAndKey()
    {
        using var client = new StubS3Client();
        var store = new S3AttachmentStore(client, "receipts");
        await using var content = new MemoryStream(Encoding.UTF8.GetBytes("receipt"));

        await store.WriteAsync("user/receipt.txt", content, CancellationToken.None);
        var result = await store.OpenReadAsync("user/receipt.txt", CancellationToken.None);
        await store.DeleteAsync("user/receipt.txt", CancellationToken.None);

        Assert.True(result.IsFound);
        await using var stored = result.Content;
        using var reader = new StreamReader(stored);
        Assert.Equal("stored", await reader.ReadToEndAsync(CancellationToken.None));
        Assert.Equal("receipts", client.PutRequest?.BucketName);
        Assert.Equal("user/receipt.txt", client.PutRequest?.Key);
        Assert.False(client.PutRequest!.AutoCloseStream);
        Assert.Equal(("receipts", "user/receipt.txt"), client.GetRequest!.Value);
        Assert.Equal(("receipts", "user/receipt.txt"), client.DeleteRequest!.Value);
    }

    [UnitFact]
    public async Task GivenReachableBucket_WhenHealthIsChecked_ThenItIsHealthy()
    {
        using var client = new StubS3Client();
        var store = new S3AttachmentStore(client, "receipts");

        Assert.True(await store.IsHealthyAsync(CancellationToken.None));
        Assert.Equal("receipts", client.HealthBucket);
    }

    [UnitFact]
    public async Task GivenUnavailableBucket_WhenHealthIsChecked_ThenItIsUnhealthy()
    {
        using var client = new StubS3Client { FailHealth = true };
        var store = new S3AttachmentStore(client, "receipts");

        Assert.False(await store.IsHealthyAsync(CancellationToken.None));
    }

    [UnitTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GivenBucket_WhenReachabilityIsChecked_ThenHeadBucketDecides(bool failing)
    {
        // Given
        using var client = new StubS3Client { FailHealth = failing };
        var store = new S3AttachmentStore(client, "receipts");

        // When
        var reachable = await store.IsReachableAsync(CancellationToken.None);

        // Then
        Assert.Equal(!failing, reachable);
        Assert.Equal("receipts", client.HealthBucket);
    }

    [UnitFact]
    public async Task GivenMissingObject_WhenOpened_ThenNotFoundIsReturned()
    {
        using var client = new StubS3Client { MissingObject = true };
        var store = new S3AttachmentStore(client, "receipts");

        var result = await store.OpenReadAsync("missing.pdf", CancellationToken.None);

        Assert.Equal(AttachmentReadStatus.NotFound, result.Status);
    }

    [UnitFact]
    public async Task GivenUnreachableBucket_WhenOpened_ThenUnavailableIsReturned()
    {
        using var client = new StubS3Client { FailRead = true };
        var store = new S3AttachmentStore(client, "receipts");

        var result = await store.OpenReadAsync("receipt.pdf", CancellationToken.None);

        Assert.Equal(AttachmentReadStatus.Unavailable, result.Status);
    }

    [UnitTheory]
    [InlineData("")]
    [InlineData("/absolute")]
    [InlineData("../parent")]
    public async Task GivenUnsafeKey_WhenWriting_ThenInputIsRejected(string key)
    {
        using var client = new StubS3Client();
        var store = new S3AttachmentStore(client, "receipts");

        await Assert.ThrowsAsync<ArgumentException>(() =>
            store.WriteAsync(key, new MemoryStream([1]), CancellationToken.None));
    }

    [UnitFact]
    public async Task GivenObjectsUnderAPrefixOverSeveralPages_WhenDeletedByPrefix_ThenEachPageIsDeletedInBatches()
    {
        var keys = Enumerable.Range(0, 2500).Select(index => $"attachments/u1/import-a1-{index:0000}").ToList();
        using var client = new StubS3Client { Listed = keys, PageSize = 1000 };
        var store = new S3AttachmentStore(client, "receipts");

        await store.DeleteByPrefixAsync("attachments/u1/import-a1-", CancellationToken.None);

        Assert.All(client.ListRequests, request =>
        {
            Assert.Equal("receipts", request.BucketName);
            Assert.Equal("attachments/u1/import-a1-", request.Prefix);
        });
        Assert.Equal(3, client.ListRequests.Count);
        Assert.Equal([1000, 1000, 500], client.DeleteBatches.Select(batch => batch.Objects.Count));
        Assert.All(client.DeleteBatches, batch => Assert.Equal("receipts", batch.BucketName));
        Assert.Equal(keys, client.DeleteBatches.SelectMany(batch => batch.Objects).Select(item => item.Key));
    }

    [UnitFact]
    public async Task GivenNoObjectUnderAPrefix_WhenDeletedByPrefix_ThenNothingIsDeleted()
    {
        using var client = new StubS3Client { Listed = [] };
        var store = new S3AttachmentStore(client, "receipts");

        await store.DeleteByPrefixAsync("attachments/u1/import-", CancellationToken.None);

        Assert.Single(client.ListRequests);
        Assert.Empty(client.DeleteBatches);
    }

    [UnitFact]
    public async Task GivenAnObjectTheBatchCouldNotDelete_WhenDeletedByPrefix_ThenItThrowsNamingTheKey()
    {
        using var client = new StubS3Client { Listed = ["attachments/u1/import-a1-x"], FailDeleteOf = "attachments/u1/import-a1-x" };
        var store = new S3AttachmentStore(client, "receipts");

        var exception = await Assert.ThrowsAsync<IOException>(() =>
            store.DeleteByPrefixAsync("attachments/u1/import-a1-", CancellationToken.None));

        Assert.Contains("attachments/u1/import-a1-x", exception.Message, StringComparison.Ordinal);
    }

    [UnitTheory]
    [InlineData("")]
    [InlineData("/attachments/")]
    [InlineData("attachments/../other/")]
    public async Task GivenUnsafePrefix_WhenDeletedByPrefix_ThenInputIsRejected(string prefix)
    {
        using var client = new StubS3Client();
        var store = new S3AttachmentStore(client, "receipts");

        await Assert.ThrowsAsync<ArgumentException>(() => store.DeleteByPrefixAsync(prefix, CancellationToken.None));
        Assert.Empty(client.ListRequests);
    }

    private sealed class StubS3Client()
        : AmazonS3Client(new AnonymousAWSCredentials(), RegionEndpoint.USEast1)
    {
        public PutObjectRequest? PutRequest { get; private set; }
        public (string Bucket, string Key)? GetRequest { get; private set; }
        public (string Bucket, string Key)? DeleteRequest { get; private set; }
        public string? HealthBucket { get; private set; }
        public bool FailHealth { get; init; }
        public bool MissingObject { get; init; }
        public bool FailRead { get; init; }
        public IReadOnlyList<string> Listed { get; init; } = [];
        public int PageSize { get; init; } = 1000;
        public string? FailDeleteOf { get; init; }
        public List<ListObjectsV2Request> ListRequests { get; } = [];
        public List<DeleteObjectsRequest> DeleteBatches { get; } = [];

        // Pages the listed keys as S3 does: at most PageSize a page, the next page named by a continuation token.
        public override Task<ListObjectsV2Response> ListObjectsV2Async(
            ListObjectsV2Request request,
            CancellationToken cancellationToken = default)
        {
            ListRequests.Add(request);
            var start = request.ContinuationToken is null ? 0 : int.Parse(request.ContinuationToken);
            var page = Listed.Where(key => key.StartsWith(request.Prefix, StringComparison.Ordinal))
                .Skip(start)
                .Take(PageSize)
                .ToList();
            var more = start + page.Count < Listed.Count(key => key.StartsWith(request.Prefix, StringComparison.Ordinal));

            return Task.FromResult(new ListObjectsV2Response
            {
                S3Objects = page.Select(key => new S3Object { Key = key }).ToList(),
                IsTruncated = more,
                NextContinuationToken = more ? (start + page.Count).ToString() : null
            });
        }

        public override Task<DeleteObjectsResponse> DeleteObjectsAsync(
            DeleteObjectsRequest request,
            CancellationToken cancellationToken = default)
        {
            DeleteBatches.Add(request);
            var failed = request.Objects.Where(item => item.Key == FailDeleteOf)
                .Select(item => new DeleteError { Key = item.Key, Code = "AccessDenied", Message = "denied" })
                .ToList();

            return Task.FromResult(new DeleteObjectsResponse { DeleteErrors = failed });
        }

        public override Task<PutObjectResponse> PutObjectAsync(
            PutObjectRequest request,
            CancellationToken cancellationToken = default)
        {
            PutRequest = request;

            return Task.FromResult(new PutObjectResponse());
        }

        public override Task<GetObjectResponse> GetObjectAsync(
            string bucketName,
            string key,
            CancellationToken cancellationToken = default)
        {
            GetRequest = (bucketName, key);
            if (FailRead)
            {
                return Task.FromException<GetObjectResponse>(new AmazonS3Exception("offline")
                {
                    StatusCode = System.Net.HttpStatusCode.ServiceUnavailable
                });
            }

            if (MissingObject)
            {
                return Task.FromException<GetObjectResponse>(new AmazonS3Exception("missing")
                {
                    StatusCode = System.Net.HttpStatusCode.NotFound
                });
            }

            return Task.FromResult(new GetObjectResponse
            {
                ResponseStream = new MemoryStream(Encoding.UTF8.GetBytes("stored"))
            });
        }

        public override Task<DeleteObjectResponse> DeleteObjectAsync(
            string bucketName,
            string key,
            CancellationToken cancellationToken = default)
        {
            DeleteRequest = (bucketName, key);

            return Task.FromResult(new DeleteObjectResponse());
        }

        public override Task<HeadBucketResponse> HeadBucketAsync(
            HeadBucketRequest request,
            CancellationToken cancellationToken = default)
        {
            HealthBucket = request.BucketName;

            return FailHealth
                ? Task.FromException<HeadBucketResponse>(new AmazonS3Exception("offline"))
                : Task.FromResult(new HeadBucketResponse());
        }
    }
}
