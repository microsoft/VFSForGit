using GVFS.Common;
using GVFS.Common.Git;
using GVFS.Common.Http;
using GVFS.Tests.Should;
using GVFS.UnitTests.Mock.Common;
using GVFS.UnitTests.Mock.Git;
using GVFS.UnitTests.Category;
using NUnit.Framework;
using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace GVFS.UnitTests.Http
{
    [TestFixture]
    public class HttpRequestorTests
    {
        [TestCase(HttpStatusCode.Unauthorized, "The credential is invalid.", true)]
        [TestCase(HttpStatusCode.Unauthorized, "Authorization failed for repository 00000000-0000-0000-0000-000000000001", true)]
        [TestCase(HttpStatusCode.Redirect, "Sign in to continue.", false)]
        [TestCase(HttpStatusCode.BadRequest, HttpRequestor.CacheServerAuthRequiredBadRequestMessage, false)]
        public void AuthenticationFailuresDoNotInferCredentialRenewal(HttpStatusCode statusCode, string serverMessage, bool shouldRetry)
        {
            const string RepoUrl = "mock://repoUrl";
            MockGitProcess gitProcess = new MockGitProcess();
            gitProcess.SetExpectedCommandResult(
                "config ",
                () => new GitProcess.Result(string.Empty, string.Empty, GitProcess.Result.GenericFailureCode),
                matchPrefix: true);
            gitProcess.SetExpectedCommandResult(
                "-c credential.\"https://dev.azure.com\".useHttpPath=true credential fill",
                () => new GitProcess.Result("username=test\r\npassword=unchanged\r\n", string.Empty, GitProcess.Result.SuccessCode));
            gitProcess.SetExpectedCommandResult(
                "-c credential.\"https://dev.azure.com\".useHttpPath=true credential reject",
                () => new GitProcess.Result(string.Empty, string.Empty, GitProcess.Result.SuccessCode));

            using MockTracer tracer = new MockTracer();
            GitAuthentication authentication = new GitAuthentication(gitProcess, RepoUrl);
            authentication.TryInitializeAndRequireAuth(tracer, out string error).ShouldEqual(true, error);
            MockGVFSEnlistment enlistment = new MockGVFSEnlistment(
                @"mock:\repo", RepoUrl, @"mock:\git", gitProcess, authentication);
            using TestHttpRequestor requestor = new TestHttpRequestor(tracer, enlistment, new ErrorResponseHandler(statusCode, serverMessage));

            for (int rejection = 1; rejection <= 2; ++rejection)
            {
                using GitEndPointResponseData response = requestor.Send();
                response.Error.Message.ShouldEqual(
                    $"Server returned error code {(int)statusCode} ({statusCode}). Original error message from server: {serverMessage}");
                response.StatusCode.ShouldEqual(statusCode);
                response.ShouldRetry.ShouldEqual(shouldRetry);
                gitProcess.CredentialRejections[RepoUrl].Count.ShouldEqual(rejection);
                authentication.IsBackingOff.ShouldEqual(rejection == 2);
            }
        }

        [TestCase]
        public void Unauthorized401RejectsCredentials()
        {
            HttpRequestor.ShouldRejectCredentials(HttpStatusCode.Unauthorized, responseBody: null)
                .ShouldEqual(true, "A 401 is a definitive auth failure and must reject credentials");
        }

        [TestCase]
        public void Redirect302RejectsCredentials()
        {
            HttpRequestor.ShouldRejectCredentials(HttpStatusCode.Redirect, responseBody: null)
                .ShouldEqual(true, "A 302 is the Azure DevOps sign-in redirect and must reject credentials");
        }

        [TestCase]
        public void BadRequest400WithAuthRequiredMessageRejectsCredentials()
        {
            // The GVFS cache server returns a 400 (instead of a 401) when the request carried
            // no parseable Basic Authorization header. That single 400 genuinely means
            // "authentication required", so it must reject credentials. We recognize it by the
            // cache server's response body.
            HttpRequestor.ShouldRejectCredentials(
                    HttpStatusCode.BadRequest,
                    HttpRequestor.CacheServerAuthRequiredBadRequestMessage)
                .ShouldEqual(true, "A 400 whose body is the cache server's auth-required message must reject credentials");
        }

        [TestCase]
        public void BadRequest400AuthRequiredMessageMatchIsCaseInsensitiveAndSubstring()
        {
            // The match is a case-insensitive substring so it stays robust if the server
            // wraps or prefixes the text.
            HttpRequestor.ShouldRejectCredentials(
                    HttpStatusCode.BadRequest,
                    "Error: a valid basic authorization header is required. (request 123)")
                .ShouldEqual(true, "The auth-required message match must be a case-insensitive substring");
        }

        [TestCase]
        public void BadRequest400WithNonAuthBodyDoesNotRejectCredentials()
        {
            // The storm case: a corrupt placeholder SHA makes the cache server return a 400
            // with an "Invalid ObjectId" body. That is NOT an auth failure and must not erase
            // a valid credential.
            HttpRequestor.ShouldRejectCredentials(
                    HttpStatusCode.BadRequest,
                    "Error processing GVFS request: Invalid ObjectId in the URI.")
                .ShouldEqual(false, "A non-auth 400 (e.g. invalid object id) must NOT reject credentials");
        }

        [TestCase]
        public void BadRequest400WithNullBodyDoesNotRejectCredentials()
        {
            HttpRequestor.ShouldRejectCredentials(HttpStatusCode.BadRequest, responseBody: null)
                .ShouldEqual(false, "A 400 with no body must NOT reject credentials");
        }

        [TestCase]
        public void CommonNonAuthStatusesDoNotRejectCredentials()
        {
            HttpRequestor.ShouldRejectCredentials(HttpStatusCode.NotFound, responseBody: null)
                .ShouldEqual(false, "A 404 must NOT reject credentials");
            HttpRequestor.ShouldRejectCredentials(HttpStatusCode.InternalServerError, responseBody: null)
                .ShouldEqual(false, "A 500 must NOT reject credentials");
            HttpRequestor.ShouldRejectCredentials(HttpStatusCode.RequestTimeout, responseBody: null)
                .ShouldEqual(false, "A 408 must NOT reject credentials");
        }

        [TestCase]
        public void AuthorityForTelemetryExcludesCredentialsAndRequestPath()
        {
            Uri uri = new Uri("https://alice:secret@cache.example.com:8443/private/path?token=sensitive#fragment");

            HttpRequestor.GetAuthorityForTelemetry(uri).ShouldEqual("cache.example.com:8443");
        }

        [TestCase("", "")]
        [TestCase("cache-01_test.example", "cache-01_test.example")]
        [TestCase("cache:\r\nname?secret", "cache___name_secret")]
        public void CacheNameTelemetryContainsOnlyIdentityCharacters(string input, string expected)
        {
            HttpRequestor.GetCacheNameForTelemetry(input).ShouldEqual(expected);
        }

        [TestCase]
        public void CacheNameTelemetryHasABoundedLength()
        {
            HttpRequestor.GetCacheNameForTelemetry(new string('a', 1000)).ShouldEqual(new string('a', 128));
        }

        [TestCase]
        [NUnit.Framework.Category(CategoryConstants.ExceptionExpected)]
        public void HeaderTimeoutChangesApplyToNewRequestsButNotTheActiveRequest()
        {
            using MockTracer tracer = new MockTracer();
            RetryConfig candidate = new RetryConfig(0, TimeSpan.FromSeconds(10));
            using GitConfigOptionsMonitor<RetryConfig> options = CreateOptionsMonitor(tracer, candidate, () => candidate);
            using TestHttpRequestor requestor = new TestHttpRequestor(
                tracer,
                new MockGVFSEnlistment(),
                new CallbackHandler(async cancellation =>
                {
                    candidate = new RetryConfig(0, TimeSpan.FromMilliseconds(20));
                    options.Refresh();
                    await Task.Delay(TimeSpan.FromMilliseconds(200), cancellation);
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("ok") };
                }),
                options);

            using (GitEndPointResponseData first = requestor.Send())
            {
                first.StatusCode.ShouldEqual(HttpStatusCode.OK);
            }

            using (GitEndPointResponseData second = requestor.Send())
            {
                second.StatusCode.ShouldEqual(HttpStatusCode.RequestTimeout);
                second.ShouldRetry.ShouldBeTrue();
            }
        }

        [TestCase(HttpStatusCode.OK)]
        [TestCase(HttpStatusCode.ServiceUnavailable)]
        [NUnit.Framework.Category(CategoryConstants.ExceptionExpected)]
        public void ResponseBodiesRetainTheReadTimeoutCapturedBeforeHeaders(HttpStatusCode status)
        {
            using MockTracer tracer = new MockTracer();
            RetryConfig candidate = new RetryConfig(0) { ReadTimeout = TimeSpan.FromMilliseconds(20) };
            using GitConfigOptionsMonitor<RetryConfig> options = CreateOptionsMonitor(tracer, candidate, () => candidate);
            using TestHttpRequestor requestor = new TestHttpRequestor(
                tracer,
                new MockGVFSEnlistment(),
                new CallbackHandler(cancellation =>
                {
                    candidate = new RetryConfig(0) { ReadTimeout = TimeSpan.FromSeconds(10) };
                    options.Refresh();
                    return Task.FromResult(new HttpResponseMessage(status) { Content = new StreamContent(new DelayedBodyStream()) });
                }),
                options);

            using (GitEndPointResponseData first = requestor.Send())
            {
                if (status == HttpStatusCode.OK)
                {
                    Assert.Throws<RetryableException>(() => first.RetryableReadToEnd());
                    first.StreamReadFailed.ShouldBeTrue();
                }
                else
                {
                    first.Error.Message.ShouldContain("response body read failed");
                }
            }

            using (GitEndPointResponseData second = requestor.Send())
            {
                if (status == HttpStatusCode.OK)
                {
                    second.RetryableReadToEnd().ShouldEqual("x");
                }
                else
                {
                    second.Error.Message.ShouldContain("Original error message from server: x");
                }
            }
        }

        [TestCase]
        [NUnit.Framework.Category(CategoryConstants.ExceptionExpected)]
        public void CallerCancellationIsNotConvertedToARetryableTimeout()
        {
            using MockTracer tracer = new MockTracer();
            using CancellationTokenSource canceled = new CancellationTokenSource();
            using TestHttpRequestor requestor = new TestHttpRequestor(
                tracer,
                new MockGVFSEnlistment(),
                new CallbackHandler(async cancellation =>
                {
                    canceled.Cancel();
                    await Task.Delay(Timeout.Infinite, cancellation);
                    return new HttpResponseMessage(HttpStatusCode.OK);
                }));

            Assert.Catch<OperationCanceledException>(() => requestor.Send(canceled.Token));
        }

        [TestCase]
        [NUnit.Framework.Category(CategoryConstants.ExceptionExpected)]
        public void PlainTransportCancellationUsesTheRetryableTimeoutPath()
        {
            using MockTracer tracer = new MockTracer();
            using TestHttpRequestor requestor = new TestHttpRequestor(
                tracer,
                new MockGVFSEnlistment(),
                new CallbackHandler(cancellation => Task.FromException<HttpResponseMessage>(new OperationCanceledException())));

            using GitEndPointResponseData response = requestor.Send();
            response.StatusCode.ShouldEqual(HttpStatusCode.RequestTimeout);
            response.ShouldRetry.ShouldBeTrue();
        }

        [TestCase]
        [NUnit.Framework.Category(CategoryConstants.ExceptionExpected)]
        public void ConfigurationQueriesCaptureOnePolicyAcrossRetries()
        {
            using MockTracer tracer = new MockTracer();
            RetryConfig candidate = new RetryConfig(1, TimeSpan.FromSeconds(10)) { ReadTimeout = TimeSpan.FromSeconds(10) };
            using GitConfigOptionsMonitor<RetryConfig> options = CreateOptionsMonitor(tracer, candidate, () => candidate);
            int sends = 0;
            using ConfigHttpRequestor requestor = new ConfigHttpRequestor(
                tracer, new MockGVFSEnlistment(), options,
                new CallbackHandler(async cancellation =>
                {
                    ++sends;
                    candidate = new RetryConfig(0, TimeSpan.FromMilliseconds(20)) { ReadTimeout = TimeSpan.FromMilliseconds(20) };
                    options.Refresh();
                    await Task.Delay(TimeSpan.FromMilliseconds(200), cancellation);
                    return new HttpResponseMessage(sends == 1 ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK)
                    {
                        Content = new StringContent("{}"),
                    };
                }));

            requestor.TryQueryGVFSConfig(false, out _, out _, out _).ShouldBeTrue();
            sends.ShouldEqual(2);
            requestor.TryQueryGVFSConfig(false, out _, out HttpStatusCode? status, out _).ShouldBeFalse();
            sends.ShouldEqual(3);
            status.ShouldEqual(HttpStatusCode.RequestTimeout);
        }

        private static GitConfigOptionsMonitor<RetryConfig> CreateOptionsMonitor(
            MockTracer tracer,
            RetryConfig initial,
            Func<RetryConfig> read)
        {
            return new GitConfigOptionsMonitor<RetryConfig>(
                tracer,
                initial,
                (CancellationToken cancellation, out RetryConfig value, out string error) =>
                {
                    value = read();
                    error = null;
                    return true;
                },
                (left, right) => left.MaxRetries == right.MaxRetries &&
                    left.Timeout == right.Timeout && left.ReadTimeout == right.ReadTimeout,
                Timeout.InfiniteTimeSpan);
        }

        private class TestHttpRequestor : HttpRequestor
        {
            public TestHttpRequestor(
                MockTracer tracer,
                MockGVFSEnlistment enlistment,
                HttpMessageHandler handler,
                Microsoft.Extensions.Options.IOptionsMonitor<RetryConfig> retryOptions = null)
                : base(tracer, new RetryConfig(), enlistment, handler, retryOptions)
            {
            }

            public GitEndPointResponseData Send(CancellationToken cancellation = default)
            {
                return this.SendRequest(
                    this.RetryConfig, GetNewRequestId(), new Uri("https://cache.example.com/objects"), HttpMethod.Get, null, cancellation);
            }
        }

        private sealed class CallbackHandler : HttpMessageHandler
        {
            private readonly Func<CancellationToken, Task<HttpResponseMessage>> send;

            public CallbackHandler(Func<CancellationToken, Task<HttpResponseMessage>> send)
            {
                this.send = send;
            }

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                return this.send(cancellationToken);
            }
        }

        private sealed class DelayedBodyStream : MemoryStream
        {
            public DelayedBodyStream()
                : base(new byte[] { (byte)'x' })
            {
            }

            public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(200), cancellationToken);
                return await base.ReadAsync(buffer, cancellationToken);
            }
        }

        private class ErrorResponseHandler : HttpMessageHandler
        {
            private readonly HttpStatusCode statusCode;
            private readonly string serverMessage;

            public ErrorResponseHandler(HttpStatusCode statusCode, string serverMessage)
            {
                this.statusCode = statusCode;
                this.serverMessage = serverMessage;
            }

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                request.Headers.Authorization.Scheme.ShouldEqual("Basic");
                return Task.FromResult(new HttpResponseMessage(this.statusCode) { Content = new StringContent(this.serverMessage) });
            }
        }
    }
}
