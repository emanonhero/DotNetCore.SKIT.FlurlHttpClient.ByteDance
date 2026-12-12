using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Flurl.Http;
using Microsoft.Extensions.Logging;
using Xunit;

namespace SKIT.FlurlHttpClient.ByteDance.DouyinOpen.UnitTests
{
    /// <summary>
    /// HTTP 日志拦截器单元测试（不发真实请求，手工构造 FlurlCall）：
    /// 请求快照脱敏、URL 去 query、业务错误（HTTP 200 + error_code≠0）提级 Warning、
    /// 超长响应正文截断、HTTP 失败提级 Warning、成功为 Information。
    /// </summary>
    public class TestCase_HttpLoggingInterceptorTests
    {
        private const string BaseUrl = "https://open.douyin.com/oauth/client_token";

        /// <summary>记录最近一次日志的级别与结构化字段值（按模板占位符顺序）。</summary>
        private sealed class RecordingLogger : ILogger
        {
            public LogLevel? Level { get; private set; }
            public object?[] Values { get; private set; } = Array.Empty<object>();
            public string? LastMessage { get; private set; }

            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                Level = logLevel;
                Values = (state as IEnumerable<KeyValuePair<string, object?>>)?
                    .Select(kv => kv.Value).ToArray() ?? Array.Empty<object>();
                LastMessage = formatter(state, exception);
            }
        }

        /// <summary>GetHttpInterceptorContext 是 SKIT.FlurlHttpClient.Common 的 internal 扩展，本测试经反射调用。</summary>
        private static readonly System.Reflection.MethodInfo GetContextMethod =
            typeof(HttpInterceptor).Assembly
                .GetType("SKIT.FlurlHttpClient.HttpInterceptorContextFlurlCallExtensions")!
                .GetMethod("GetHttpInterceptorContext")!;

        private static HttpInterceptorContext BuildContext(HttpStatusCode statusCode, string responseBody)
        {
            var call = new FlurlCall
            {
                Request = new FlurlRequest(BaseUrl),
                HttpRequestMessage = new HttpRequestMessage(HttpMethod.Get, BaseUrl),
                HttpResponseMessage = new HttpResponseMessage(statusCode)
                {
                    Content = new StringContent(responseBody)
                },
            };
            return (HttpInterceptorContext)GetContextMethod.Invoke(null, new object[] { call })!;
        }

        private static Models.OAuthClientTokenRequest BuildRequestWithSecret()
        {
            return new Models.OAuthClientTokenRequest
            {
                ClientKey = "tt8f8f8f8f8f8f8f8f",
                ClientSecret = "SUPER-SECRET-VALUE",
            };
        }

        [Theory]
        [InlineData("access_token")]
        [InlineData("AccessToken")]
        [InlineData("refresh-token")]
        [InlineData("client_secret")]
        [InlineData("CLIENT_SECRET")]
        [InlineData("signature_v2")]
        [InlineData("authorization")]
        [InlineData("encryptedData")]
        [InlineData("code")]
        public void IsSensitive_True_For_Credential_Names(string name)
        {
            Assert.True(InvokeIsSensitive(name));
        }

        [Theory]
        [InlineData("poi_id")]
        [InlineData("cursor")]
        [InlineData("open_id")]
        [InlineData("description")]
        [InlineData("encode")]
        [InlineData("sign")]
        public void IsSensitive_False_For_Normal_Names(string name)
        {
            Assert.False(InvokeIsSensitive(name));
        }

        [Fact]
        public void IsSensitive_Over_Matches_Containing_Words()
        {
            // token/secret/password/signature 采用 Contains 匹配（宁多遮不漏遮），含这些词素的复合名一并遮盖。
            Assert.True(InvokeIsSensitive("signatureless"));
            Assert.True(InvokeIsSensitive("tokens"));
        }

        private static bool InvokeIsSensitive(string name)
        {
            var method = typeof(DouyinOpenHttpLoggingInterceptor)
                .GetMethod("IsSensitive", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
            Assert.NotNull(method);
            return (bool)method!.Invoke(null, new object[] { name })!;
        }

        [Fact]
        public async Task CaptureRequest_Redacts_Secret_In_Snapshot()
        {
            var logger = new RecordingLogger();
            var interceptor = new DouyinOpenHttpLoggingInterceptor(logger);
            var flurlRequest = new FlurlRequest(BaseUrl);
            var request = BuildRequestWithSecret();

            interceptor.CaptureRequest(flurlRequest, request);

            // 快照按 FlurlRequest 引用关联（真实管线中 call.Request 即 CreateFlurlRequest 返回的同一实例）
            var call = new FlurlCall
            {
                Request = flurlRequest,
                HttpRequestMessage = new HttpRequestMessage(HttpMethod.Get, BaseUrl),
                HttpResponseMessage = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"data\":{\"error_code\":0},\"extra\":{\"error_code\":0}}")
                },
            };
            await interceptor.AfterCallAsync((HttpInterceptorContext)GetContextMethod.Invoke(null, new object[] { call })!);

            Assert.NotNull(logger.Values);
            var requestModel = Assert.IsType<string>(logger.Values[2]);
            Assert.Contains("[REDACTED]", requestModel);
            Assert.DoesNotContain("SUPER-SECRET-VALUE", requestModel);
            Assert.Contains("\"client_key\":\"tt8f8f8f8f8f8f8f8f\"", requestModel);
        }

        [Fact]
        public async Task AfterCall_Logs_Url_Without_Query()
        {
            var logger = new RecordingLogger();
            var interceptor = new DouyinOpenHttpLoggingInterceptor(logger);
            var call = new FlurlCall
            {
                Request = new FlurlRequest(BaseUrl + "?access_token=SECRET-TOKEN"),
                HttpRequestMessage = new HttpRequestMessage(HttpMethod.Get, BaseUrl + "?access_token=SECRET-TOKEN"),
                HttpResponseMessage = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"data\":{\"error_code\":0}}")
                },
            };

            await interceptor.AfterCallAsync((HttpInterceptorContext)GetContextMethod.Invoke(null, new object[] { call })!);

            Assert.DoesNotContain("SECRET-TOKEN", logger.LastMessage);
            Assert.Equal(BaseUrl, logger.Values[1]);
        }

        [Fact]
        public async Task AfterCall_Escalates_Business_Error_To_Warning()
        {
            // 生产实证形态：HTTP 200 + data.error_code=2190008（access_token 过期）
            var logger = new RecordingLogger();
            var interceptor = new DouyinOpenHttpLoggingInterceptor(logger);
            var body = "{\"data\":{\"error_code\":2190008,\"description\":\"access_token过期\"},\"extra\":{\"error_code\":2190008,\"logid\":\"x\"}}";

            await interceptor.AfterCallAsync(BuildContext(HttpStatusCode.OK, body));

            Assert.Equal(LogLevel.Warning, logger.Level);
        }

        [Theory]
        [InlineData("{\"extra\":{\"error_code\":\"2190008\"}}", true)]
        [InlineData("{\"extra\":{\"sub_error_code\":1234}}", true)]
        [InlineData("{\"data\":{\"error_code\":0},\"extra\":{\"error_code\":0,\"sub_error_code\":0}}", false)]
        [InlineData("{\"data\":{\"access_token\":\"tok\",\"expires_in\":7200}}", false)]
        [InlineData("not-json-at-all", false)]
        public async Task AfterCall_Business_Error_Detection_Matches_Envelope(string body, bool expectWarning)
        {
            var logger = new RecordingLogger();
            var interceptor = new DouyinOpenHttpLoggingInterceptor(logger);

            await interceptor.AfterCallAsync(BuildContext(HttpStatusCode.OK, body));

            Assert.Equal(expectWarning ? LogLevel.Warning : LogLevel.Information, logger.Level);
        }

        [Fact]
        public async Task AfterCall_Truncates_Long_Response_Body()
        {
            var logger = new RecordingLogger();
            var interceptor = new DouyinOpenHttpLoggingInterceptor(logger);
            var longBody = "{\"data\":{\"padding\":\"" + new string('x', DouyinOpenHttpLoggingInterceptor.MaxLoggedBodyLength * 2) + "\"}}";

            await interceptor.AfterCallAsync(BuildContext(HttpStatusCode.OK, longBody));

            var loggedBody = Assert.IsType<string>(logger.Values[4]);
            Assert.Contains("(truncated, total ", loggedBody);
            Assert.True(loggedBody.Length < longBody.Length);
        }

        [Fact]
        public async Task AfterCall_Http_Failure_Is_Warning()
        {
            var logger = new RecordingLogger();
            var interceptor = new DouyinOpenHttpLoggingInterceptor(logger);

            await interceptor.AfterCallAsync(BuildContext(HttpStatusCode.InternalServerError, "{\"errcode\":-1}"));

            Assert.Equal(LogLevel.Warning, logger.Level);
        }

        [Fact]
        public async Task AfterCall_Success_Is_Information()
        {
            var logger = new RecordingLogger();
            var interceptor = new DouyinOpenHttpLoggingInterceptor(logger);

            await interceptor.AfterCallAsync(BuildContext(HttpStatusCode.OK,
                "{\"data\":{\"error_code\":0},\"extra\":{\"error_code\":0,\"sub_error_code\":0}}"));

            Assert.Equal(LogLevel.Information, logger.Level);
        }

        [Fact]
        public void CaptureRequest_Does_Not_Throw_On_Request_Without_Sensitive_Fields()
        {
            var logger = new RecordingLogger();
            var interceptor = new DouyinOpenHttpLoggingInterceptor(logger);

            interceptor.CaptureRequest(new FlurlRequest(BaseUrl), new Models.OAuthClientTokenRequest());
        }
    }
}
