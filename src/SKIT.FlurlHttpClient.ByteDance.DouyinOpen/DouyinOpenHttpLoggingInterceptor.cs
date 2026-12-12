using System;
using System.Linq;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Flurl.Http;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace SKIT.FlurlHttpClient.ByteDance.DouyinOpen
{
    internal sealed class DouyinOpenHttpLoggingInterceptor : HttpInterceptor
    {
        /// <summary>响应/请求快照写入日志的最大长度（字符），超出截断，防止大响应（列表、文件下载）灌爆日志与内存。</summary>
        internal const int MaxLoggedBodyLength = 4096;

        private readonly ILogger _logger;
        private readonly ConditionalWeakTable<IFlurlRequest, string> _requestSnapshots = new();

        /// <summary>使用调用方提供的日志记录器初始化抖音 HTTP 日志拦截器。</summary>
        /// <param name="logger">记录 HTTP 调用结果的日志记录器。</param>
        public DouyinOpenHttpLoggingInterceptor(ILogger logger) => _logger = logger;

        /// <summary>捕获 SDK 请求对象的脱敏 JSON 快照，并与当前 HTTP 请求关联。</summary>
        /// <param name="httpRequest">用于关联快照与响应的 Flurl 请求。</param>
        /// <param name="sdkRequest">发送前的抖音 SDK 请求对象，不会被此方法修改。</param>
        internal void CaptureRequest(IFlurlRequest httpRequest, DouyinOpenRequest sdkRequest)
        {
            if (!_logger.IsEnabled(LogLevel.Information) && !_logger.IsEnabled(LogLevel.Warning))
                return;

            try
            {
                var snapshot = JObject.FromObject(sdkRequest);
                var sensitiveFields = snapshot.Descendants().OfType<JProperty>()
                    .Where(property => IsSensitive(property.Name)).ToArray();
                foreach (var field in sensitiveFields)
                    field.Value = "[REDACTED]";
                _requestSnapshots.Add(httpRequest, snapshot.ToString(Formatting.None));
            }
            catch (Exception)
            {
                // An unserializable diagnostic snapshot must not prevent the HTTP request.
                // 不限定 JsonException：模型上的反射/序列化器异常同样不应打断真实调用。
            }
        }

        /// <summary>根据字段名判断该字段是否需要在请求快照中遮盖。</summary>
        /// <param name="name">JSON 字段名，匹配时忽略大小写、下划线和连字符。</param>
        /// <returns>字段需要遮盖时返回 <see langword="true"/>。</returns>
        private static bool IsSensitive(string name)
        {
            var key = name.Replace("_", "").Replace("-", "").ToLowerInvariant();
            return key.Contains("token") || key.Contains("secret") || key.Contains("password") ||
                   key.Contains("signature") ||
                   key is "authorization" or "code" or "encrypteddata" or "encryptedcode";
        }

        /// <summary>在 HTTP 调用结束后统一输出脱敏请求快照、响应正文、状态码、耗时及异常类型。</summary>
        /// <param name="context">包含 HTTP 请求、响应及调用结果的拦截上下文。</param>
        /// <param name="cancellationToken">已取消时跳过响应正文读取。</param>
        public override async Task AfterCallAsync(HttpInterceptorContext context, CancellationToken cancellationToken = default)
        {
            var call = context.FlurlCall;
            var request = call.HttpRequestMessage;
            var response = call.HttpResponseMessage;
            var uri = response?.RequestMessage?.RequestUri ?? request?.RequestUri;
            if (uri == null || (!_logger.IsEnabled(LogLevel.Information) && !_logger.IsEnabled(LogLevel.Warning)))
                return;

            string? responseBody = null;
            string? responseReadError = null;
            try
            {
                if (response?.Content != null && !cancellationToken.IsCancellationRequested)
                {
                    // HttpContent buffers this read for the SDK's subsequent deserialization.
                    responseBody = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is HttpRequestException || ex is InvalidOperationException ||
                ex is System.IO.IOException || ex is OperationCanceledException)
            {
                responseReadError = ex.GetType().Name;
            }

            var level = call.Exception != null || (response != null && !response.IsSuccessStatusCode)
                ? LogLevel.Warning : LogLevel.Information;

            // 抖音业务错误常态为 HTTP 200 + error_code≠0（如 2190008 access_token 过期），仅按
            // HTTP 状态分级会漏报；解析业务码后提级为 Warning。配置只启用 Information 时仍按
            // Information 输出，保证升级前后的日志可见性不回退。
            if (level == LogLevel.Information && IsBusinessError(responseBody) && _logger.IsEnabled(LogLevel.Warning))
                level = LogLevel.Warning;

            if (!_logger.IsEnabled(level))
                return;

            _requestSnapshots.TryGetValue(context.FlurlRequest, out var requestModel);

            _logger.Log(level,
                "[抖音SDK接口调用] method={Method} url={Url} requestModel={requestModel} status={HttpStatus} response={Response} elapsedMs={ElapsedMs} exceptionType={ExceptionType} responseReadError={ResponseReadError}",
                request?.Method.Method, uri.GetLeftPart(UriPartial.Path), Truncate(requestModel), response == null ? (int?)null : (int)response.StatusCode, Truncate(responseBody),
                call.Duration?.TotalMilliseconds, call.Exception?.GetType().Name, responseReadError);
        }

        /// <summary>判断 HTTP 成功的响应正文是否携带非零抖音业务错误码（data.error_code / extra.error_code / extra.sub_error_code 任一非零）。</summary>
        private static bool IsBusinessError(string? responseBody)
        {
            if (string.IsNullOrEmpty(responseBody))
                return false;
            try
            {
                var json = JObject.Parse(responseBody);
                return IsNonZeroErrorCode(json["data"]?["error_code"]) ||
                       IsNonZeroErrorCode(json["extra"]?["error_code"]) ||
                       IsNonZeroErrorCode(json["extra"]?["sub_error_code"]);
            }
            catch (Exception)
            {
                // 非 JSON 响应（如文件下载）不参与业务分级。
                return false;
            }
        }

        /// <summary>错误码可能以数字或字符串形式下发（SDK 启用 AllowReadingFromString），两种形态都兼容。</summary>
        private static bool IsNonZeroErrorCode(JToken? token)
        {
            if (token == null || token.Type == JTokenType.Null)
                return false;
            try
            {
                return token.Value<long>() != 0;
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>超长内容截断并标注原始长度，避免单条日志过大。</summary>
        private static string? Truncate(string? content)
        {
            if (content == null || content.Length <= MaxLoggedBodyLength)
                return content;
            // 不用 span 版 Concat：net462 目标无对应重载
            return content.Substring(0, MaxLoggedBodyLength) + $"…(truncated, total {content.Length} chars)";
        }
    }
}
