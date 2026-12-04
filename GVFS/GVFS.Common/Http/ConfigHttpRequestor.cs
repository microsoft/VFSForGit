using GVFS.Common.Tracing;
using Microsoft.Extensions.Options;
using System;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;

namespace GVFS.Common.Http
{
    public class ConfigHttpRequestor : HttpRequestor
    {
        private readonly string repoUrl;

        public ConfigHttpRequestor(ITracer tracer, Enlistment enlistment, RetryConfig retryConfig)
            : base(tracer, retryConfig, enlistment)
        {
            this.repoUrl = enlistment.RepoUrl;
        }

        public ConfigHttpRequestor(ITracer tracer, Enlistment enlistment, IOptionsMonitor<RetryConfig> retryOptions)
            : base(tracer, retryOptions, enlistment)
        {
            this.repoUrl = enlistment.RepoUrl;
        }

        internal ConfigHttpRequestor(ITracer tracer, Enlistment enlistment, IOptionsMonitor<RetryConfig> retryOptions, HttpMessageHandler handler)
            : base(tracer, null, enlistment, handler, retryOptions)
        {
            this.repoUrl = enlistment.RepoUrl;
        }

        public bool TryQueryGVFSConfig(bool logErrors, out ServerGVFSConfig serverGVFSConfig, out HttpStatusCode? httpStatus, out string errorMessage)
        {
            serverGVFSConfig = null;
            httpStatus = null;
            errorMessage = null;

            Uri gvfsConfigEndpoint;
            string gvfsConfigEndpointString = this.repoUrl + GVFSConstants.Endpoints.GVFSConfig;
            try
            {
                gvfsConfigEndpoint = new Uri(gvfsConfigEndpointString);
            }
            catch (UriFormatException e)
            {
                EventMetadata metadata = new EventMetadata();
                metadata.Add("Method", nameof(this.TryQueryGVFSConfig));
                metadata.Add("Exception", e.ToString());
                metadata.Add("Url", gvfsConfigEndpointString);
                this.Tracer.RelatedError(10193, metadata, "UriFormatException when constructing Uri", Keywords.Network);

                return false;
            }

            long requestId = HttpRequestor.GetNewRequestId();
            RetryConfig retryConfig = this.RetryConfig;
            RetryWrapper<ServerGVFSConfig> retrier = new RetryWrapper<ServerGVFSConfig>(retryConfig.MaxAttempts, CancellationToken.None, tracer: logErrors ? this.Tracer : null);

            if (logErrors)
            {
                retrier.OnFailure += RetryWrapper<ServerGVFSConfig>.StandardErrorHandler(this.Tracer, requestId, "QueryGvfsConfig");
            }

            RetryWrapper<ServerGVFSConfig>.InvocationResult output = retrier.Invoke(
                tryCount =>
                {
                    using (GitEndPointResponseData response = this.SendRequest(
                        retryConfig,
                        requestId,
                        gvfsConfigEndpoint,
                        HttpMethod.Get,
                        requestContent: null,
                        cancellationToken: CancellationToken.None))
                    {
                        if (response.HasErrors)
                        {
                            return new RetryWrapper<ServerGVFSConfig>.CallbackResult(response.Error, response.ShouldRetry);
                        }

                        try
                        {
                            string configString = response.RetryableReadToEnd();
                            ServerGVFSConfig config = GVFSJsonOptions.Deserialize<ServerGVFSConfig>(configString);
                            return new RetryWrapper<ServerGVFSConfig>.CallbackResult(config);
                        }
                        catch (JsonException e)
                        {
                            return new RetryWrapper<ServerGVFSConfig>.CallbackResult(e, shouldRetry: false);
                        }
                    }
                });

            if (output.Succeeded)
            {
                serverGVFSConfig = output.Result;
                httpStatus = HttpStatusCode.OK;
                return true;
            }

            GitObjectsHttpException httpException = output.Error as GitObjectsHttpException;
            if (httpException != null)
            {
                httpStatus = httpException.StatusCode;
                errorMessage = httpException.Message;
            }

            if (logErrors)
            {
                this.Tracer.RelatedError(10194,
                    new EventMetadata
                    {
                        { "Exception", output.Error.ToString() }
                    },
                    $"{nameof(this.TryQueryGVFSConfig)} failed");
            }

            return false;
        }
    }
}
