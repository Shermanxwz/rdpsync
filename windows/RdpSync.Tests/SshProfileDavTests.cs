// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using _1RM.Service.Ssh;
using _1RM.Service.Sync;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace RdpSync.Tests;

[TestClass]
public sealed class SshProfileDavTests
{
    private const string Collection = "https://example.invalid/dav/";
    private const string Target = Collection + SshProfileDav.FileName;
    private static readonly SshProfileWire[] Rows = Array.Empty<SshProfileWire>();
    private static readonly byte[] Document = Encoding.UTF8.GetBytes(SshProfileCodec.Encode(Rows));

    [TestMethod]
    public async Task ExistingDocumentUsesTheExactStrongTag()
    {
        using var fake = new FakeHttp(Present("\"v1\""), new HttpResponseMessage(HttpStatusCode.NoContent));
        using var client = new HttpClient(fake);
        var dav = new SshProfileDav(Target, "fixture", "fake", client);
        var existing = await dav.DownloadAsync();
        Assert.IsTrue(existing.Exists);
        Assert.IsTrue(existing.CanUpdate);
        Assert.AreEqual(0, existing.Profiles.Count);
        await dav.UploadAsync(existing, Rows);
        Assert.AreEqual(2, fake.Requests.Count);
        Assert.AreEqual((HttpMethod.Get, Target, "", "", "Basic"), fake.Requests[0]);
        Assert.AreEqual((HttpMethod.Put, Target, "\"v1\"", "", "Basic"), fake.Requests[1]);
    }

    [TestMethod]
    public async Task MissingDocumentWritesCreateOnlyAndDoesNotRetryConflict()
    {
        using var fake = new FakeHttp(new HttpResponseMessage(HttpStatusCode.NotFound),
            new HttpResponseMessage(HttpStatusCode.PreconditionFailed));
        using var client = new HttpClient(fake);
        var dav = new SshProfileDav(Collection, "fixture", "fake", client);
        var existing = await dav.DownloadAsync();
        Assert.IsFalse(existing.Exists);
        Assert.IsTrue(existing.CanUpdate);
        Assert.AreEqual(0, existing.Profiles.Count);
        var error = await Assert.ThrowsExceptionAsync<WebDavSyncException>(() => dav.UploadAsync(existing, Rows));
        Assert.AreEqual((int?)412, error.StatusCode);
        Assert.AreEqual(2, fake.Requests.Count);
        Assert.AreEqual((HttpMethod.Put, Target, "", "*", "Basic"), fake.Requests[1]);
    }

    [TestMethod]
    public async Task WeakAbsentInvalidAndMultipleTagsNeverPermitAnOverwrite()
    {
        foreach (var tags in new[] {
            Array.Empty<string>(),
            new[] {"W/\"v1\""},
            new[] {"*"},
            new[] {"\"tag with space\""},
            new[] {"\"a\"", "\"b\""},
            new[] {"\"" + new string('v', 129) + "\""}
        })
        {
            using var fake = new FakeHttp(Present(tags));
            using var client = new HttpClient(fake);
            var dav = new SshProfileDav(Collection, "fixture", "fake", client);
            var existing = await dav.DownloadAsync();
            Assert.IsTrue(existing.Exists);
            Assert.IsFalse(existing.CanUpdate);
            await Assert.ThrowsExceptionAsync<WebDavSyncException>(() => dav.UploadAsync(existing, Rows));
            Assert.AreEqual(1, fake.Requests.Count);
        }
    }

    [TestMethod]
    public async Task CredentialLikeOrInvalidUtf8DocumentIsRejectedWithoutEcho()
    {
        foreach (var body in new[] {
            Encoding.UTF8.GetBytes("{\"schema\":1,\"format\":\"rdpsync-ssh-profiles\",\"profiles\":[],\"password\":\"fake-test-marker\"}"),
            new byte[] { 0xff, 0xff }
        })
        {
            using var fake = new FakeHttp(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(body) });
            using var client = new HttpClient(fake);
            var dav = new SshProfileDav(Collection, "fixture", "fake", client);
            var error = await Assert.ThrowsExceptionAsync<WebDavSyncException>(() => dav.DownloadAsync());
            Assert.IsFalse(error.Message.Contains("fake-test-marker", StringComparison.Ordinal));
            Assert.AreEqual(1, fake.Requests.Count);
        }
    }

    [TestMethod]
    public async Task WrongInstanceOrTargetCannotUseSnapshot()
    {
        using var fake = new FakeHttp(Present("\"v1\""));
        using var client = new HttpClient(fake);
        var dav = new SshProfileDav(Collection, "fixture", "fake", client);
        var existing = await dav.DownloadAsync();
        var alternate = new SshProfileDav("https://example.invalid/another/", "fixture", "fake", client);
        await Assert.ThrowsExceptionAsync<WebDavSyncException>(() => alternate.UploadAsync(existing, Rows));
        Assert.AreEqual(1, fake.Requests.Count);
    }

    [TestMethod]
    public async Task DisallowedStatusesNeverBecomeAnAbsentSnapshot()
    {
        foreach (var code in new[] { 206, 301, 302, 307, 308, 401, 403, 500 })
        {
            using var response = new HttpResponseMessage((HttpStatusCode)code);
            response.Headers.Location = new Uri("https://other.invalid/");
            using var fake = new FakeHttp(response);
            using var client = new HttpClient(fake);
            var dav = new SshProfileDav(Collection, "fixture", "fake", client);
            var error = await Assert.ThrowsExceptionAsync<WebDavSyncException>(() => dav.DownloadAsync());
            Assert.AreEqual((int?)code, error.StatusCode);
            Assert.AreEqual(1, fake.Requests.Count);
        }
    }

    [TestMethod]
    public async Task OversizedStreamWithoutLengthIsRejectedAtTheBoundary()
    {
        using var stream = new UnseekableBody(SshProfileDav.MaxBodyBytes + 128);
        using var fake = new FakeHttp(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(stream) });
        using var client = new HttpClient(fake);
        var dav = new SshProfileDav(Collection, "fixture", "fake", client);
        await Assert.ThrowsExceptionAsync<WebDavSyncException>(() => dav.DownloadAsync());
        Assert.AreEqual(SshProfileDav.MaxBodyBytes + 1, stream.ReadBytes);
    }

    [TestMethod]
    public void RejectsUnencryptedNonLoopbackAndUrlCredentials()
    {
        Assert.ThrowsException<WebDavSyncException>(() => new SshProfileDav("http://example.invalid/", "fixture", "fake"));
        Assert.ThrowsException<WebDavSyncException>(() => new SshProfileDav("https://user@example.invalid/", "fixture", "fake"));
        Assert.ThrowsException<WebDavSyncException>(() => new SshProfileDav("https://example.invalid/?query=x", "fixture", "fake"));
        _ = new SshProfileDav("http://127.0.0.1:39123/dav/", "fixture", "fake");
    }

    private static HttpResponseMessage Present(params string[] tags)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Document) };
        if (tags.Length != 0)
            response.Headers.TryAddWithoutValidation("ETag", tags);
        return response;
    }

    private sealed class FakeHttp(params HttpResponseMessage[] responses) : HttpMessageHandler
    {
        private readonly Queue<HttpResponseMessage> _pending = new(responses);
        internal readonly List<(HttpMethod Method, string Url, string IfMatch, string IfNoneMatch, string AuthScheme)> Requests = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Requests.Add((request.Method, request.RequestUri!.AbsoluteUri,
                request.Headers.NonValidated.TryGetValues("If-Match", out var ifMatch) ? ifMatch.ToString() : "",
                request.Headers.NonValidated.TryGetValues("If-None-Match", out var ifNoneMatch) ? ifNoneMatch.ToString() : "",
                request.Headers.Authorization?.Scheme ?? ""));
            if (!_pending.TryDequeue(out var response))
                throw new InvalidOperationException("Unexpected extra request in test fixture.");
            return Task.FromResult(response);
        }
    }

    private sealed class UnseekableBody(int length) : Stream
    {
        internal int ReadBytes { get; private set; }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override int Read(Span<byte> buffer)
        {
            var count = Math.Min(buffer.Length, length - ReadBytes);
            buffer[..count].Fill(0x7b);
            ReadBytes += count;
            return count;
        }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(Read(buffer.Span));
        }
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
