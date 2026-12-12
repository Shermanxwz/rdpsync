// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;
using _1RM.Service.Sync;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace RdpSync.Tests;

[TestClass]
public sealed class WebDavProbeTests
{
    [TestMethod]
    public async Task ProbeOnlyDeletesTheMarkerItCreatedAndReadBack()
    {
        var peer = new ProbePeer();
        using var client = new HttpClient(peer);
        var service = new WebDavSyncService(client);
        Task<string> Test() => service.TestConnectionAsync("https://example.invalid/dav/", "测试", "临时-ß");

        await Test();
        peer.RejectWrites = true;
        await Assert.ThrowsExceptionAsync<WebDavSyncException>(() => Test());
        peer.RejectWrites = false;
        peer.Changed = true;
        await Assert.ThrowsExceptionAsync<WebDavSyncException>(() => Test());

        Assert.AreEqual(3, peer.Names.Count);
        Assert.AreEqual(1, peer.Deletes);
    }

    private sealed class ProbePeer : HttpMessageHandler
    {
        public readonly HashSet<string> Names = new();
        public bool RejectWrites;
        public bool Changed;
        public int Deletes;
        private string _marker = "";
        private string _path = "";

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.AreEqual("Basic " + Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes("测试:临时-ß")),
                request.Headers.Authorization!.ToString());
            var path = request.RequestUri!.AbsolutePath;
            switch (request.Method.Method)
            {
                case "PROPFIND":
                    return new HttpResponseMessage(HttpStatusCode.MultiStatus);
                case "PUT":
                    _path = path;
                    StringAssert.StartsWith(path, "/dav/.rdpsync_webdav_test-");
                    Assert.AreEqual("*", request.Headers.IfNoneMatch.ToString());
                    Names.Add(path);
                    _marker = await request.Content!.ReadAsStringAsync(ct);
                    return new HttpResponseMessage(RejectWrites ? HttpStatusCode.PreconditionFailed : HttpStatusCode.Created);
                case "GET":
                    Assert.AreEqual(_path, path);
                    var response = new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(Changed ? "changed" : _marker)
                    };
                    response.Headers.ETag = new EntityTagHeaderValue("\"original\"");
                    return response;
                case "DELETE":
                    Assert.AreEqual(_path, path);
                    Assert.AreEqual("\"original\"", request.Headers.IfMatch.ToString());
                    Deletes++;
                    return new HttpResponseMessage(HttpStatusCode.NoContent);
                default:
                    throw new InvalidOperationException("Unexpected test request.");
            }
        }
    }
}
