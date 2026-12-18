using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace VrcaUploader
{
    // HTTP 传输层 + 文件上传协议层。这些成员原先散落在 VrcaCore.cs 的 4000+ 行里，
    // 与登录/上传编排/日志/清理逻辑混在一起。拆出来之后，VrcaCore.cs 只留业务编排，
    // 这里只负责"把字节可靠地送到 VRChat 的对象存储"。
    public partial class VrcaClient
    {

        string UploadFile(string filename, string friendlyFileName, Dictionary<string, string> cookies, out string signatureFilePath)
        {
            CheckCancelled();
            signatureFilePath = "";
            var extension = Path.GetExtension(filename);
            var mimeType = GetMimeType(extension);
            var createBody = new Dictionary<string, object>();
            createBody["name"] = friendlyFileName;
            createBody["mimeType"] = mimeType;
            createBody["extension"] = extension;

            Log("[FILE] 创建文件记录: " + friendlyFileName);
            var create = SendApi("POST", "file", cookies, createBody, null);
            EnsureSuccess(create, "file");
            var currentFile = ParseJsonObject(create.Text);
            var fileId = GetJsonString(currentFile, "id");
            if (string.IsNullOrEmpty(fileId))
                throw new InvalidOperationException("file 响应未包含 id。");

            var fileSize = new FileInfo(filename).Length;

            signatureFilePath = Path.Combine(ResolveWorkDirectory(_runtimeDir), "vrca_sig_" + Guid.NewGuid().ToString("N") + ".sig");
            RegisterActiveTempArtifact(signatureFilePath);
            byte[] fileMd5Bytes;
            byte[] sigMd5Bytes;
            GenerateSignature(filename, signatureFilePath, out fileMd5Bytes, out sigMd5Bytes);
            CheckCancelled();
            var fileMd5 = Convert.ToBase64String(fileMd5Bytes);
            var sigMd5 = Convert.ToBase64String(sigMd5Bytes);
            var sigSize = new FileInfo(signatureFilePath).Length;

            var versionBody = new Dictionary<string, object>();
            versionBody["signatureMd5"] = sigMd5;
            versionBody["signatureSizeInBytes"] = sigSize;
            versionBody["fileMd5"] = fileMd5;
            versionBody["fileSizeInBytes"] = fileSize;

            var version = SendApi("POST", "file/" + Uri.EscapeDataString(fileId), cookies, versionBody, null);
            EnsureSuccess(version, "file/" + fileId);
            currentFile = ParseJsonObject(version.Text);

            var latest = GetLatestVersionEntry(currentFile);
            var versionNumber = GetLatestVersionNumber(currentFile);
            var fileDescriptor = AsDictionary(GetJsonValue(latest, "file"));
            var signatureDescriptor = AsDictionary(GetJsonValue(latest, "signature"));

            Log("[FILE] 上传文件数据...");
            CheckCancelled();
            UploadDescriptor(filename, "file", fileId, versionNumber, fileDescriptor, mimeType, fileMd5Bytes, cookies);

            Log("[FILE] 上传签名数据...");
            CheckCancelled();
            UploadDescriptor(signatureFilePath, "signature", fileId, versionNumber, signatureDescriptor, GetMimeType(".sig"), sigMd5Bytes, cookies);

            CheckCancelled();
            return WaitForFileUrl(fileId, cookies);
        }

        void UploadDescriptor(string filename, string uploadType, string fileId, int versionNumber, Dictionary<string, object> descriptor, string mimeType, byte[] md5Bytes, Dictionary<string, string> cookies)
        {
            var status = GetJsonString(descriptor, "status");
            var category = GetJsonString(descriptor, "category");
            if (!string.Equals(status, "waiting", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException(uploadType + " 上传状态非 waiting: " + status);
            if (string.Equals(category, "simple", StringComparison.OrdinalIgnoreCase))
                UploadSimple(filename, uploadType, fileId, versionNumber, mimeType, md5Bytes, cookies);
            else
                UploadMultipart(filename, uploadType, fileId, versionNumber, cookies);
        }

        void UploadSimple(string filename, string uploadType, string fileId, int versionNumber, string mimeType, byte[] md5Bytes, Dictionary<string, string> cookies)
        {
            CheckCancelled();
            var start = SendApi("PUT", "file/" + fileId + "/" + versionNumber + "/" + uploadType + "/start", cookies, null, null);
            EnsureSuccess(start, uploadType + "/start");
            var startJson = ParseJsonObject(start.Text);
            var uploadUrl = GetJsonString(startJson, "url");
            if (string.IsNullOrEmpty(uploadUrl))
                throw new InvalidOperationException("upload start 未返回 URL。");

            var result = WithRetry("simple " + uploadType, delegate
            {
                CheckCancelled();
                var response = UploadFileToUrl(uploadUrl, filename, mimeType, md5Bytes, cookies);
                ThrowIfTransientUploadResponse(response, "simple " + uploadType);
                return response;
            });
            EnsureSuccess(result, "simple " + uploadType);

            CheckCancelled();
            var finish = SendApi("PUT", "file/" + fileId + "/" + versionNumber + "/" + uploadType + "/finish", cookies, null, null);
            EnsureSuccess(finish, uploadType + "/finish");
            Log("[FILE] " + uploadType + " 上传完成。");
        }

        void UploadMultipart(string filename, string uploadType, string fileId, int versionNumber, Dictionary<string, string> cookies)
        {
            CheckCancelled();
            var fileSize = new FileInfo(filename).Length;
            var parallelParts = GetParallelMultipartCount(fileSize);
            if (parallelParts > 1)
            {
                UploadMultipartParallel(filename, uploadType, fileId, versionNumber, cookies, parallelParts);
                return;
            }

            var partSize = GetMultipartPartSize(fileSize);
            var statusResp = SendApi("GET", "file/" + fileId + "/" + versionNumber + "/" + uploadType + "/status", cookies, null, null);
            EnsureSuccess(statusResp, uploadType + "/status");
            var statusJson = ParseJsonObject(statusResp.Text);
            var nextPartNumber = Math.Max(1, GetJsonInt(statusJson, "nextPartNumber", 1));
            var etags = new List<object>();
            var existingEtags = GetJsonList(statusJson, "etags");
            if (existingEtags != null)
                foreach (var etag in existingEtags)
                    if (etag != null) etags.Add(Convert.ToString(etag));

            using (var stream = File.OpenRead(filename))
            {
                var parts = Math.Max(1, (int)Math.Ceiling((double)stream.Length / partSize));
                Log("[FILE] " + uploadType + " 分块大小: " + FormatByteCount(partSize) + ", 共 " + parts + " 片。");
                var buffer = new byte[partSize];
                if (nextPartNumber > 1)
                    stream.Position = (long)(nextPartNumber - 1) * partSize;

                for (var partNumber = nextPartNumber; partNumber <= parts; partNumber++)
                {
                    CheckCancelled();
                    var bytesToRead = partNumber < parts ? partSize : (int)(stream.Length - stream.Position);
                    var bytesRead = ReadExact(stream, buffer, bytesToRead);
                    var sized = new byte[bytesRead];
                    Array.Copy(buffer, sized, bytesRead);

                    Log("[FILE] 上传 " + uploadType + " part " + partNumber + "/" + parts + "...");
                    var start = SendApi("PUT", "file/" + fileId + "/" + versionNumber + "/" + uploadType + "/start?partNumber=" + partNumber, cookies, null, null);
                    EnsureSuccess(start, uploadType + "/start part " + partNumber);
                    var startJson = ParseJsonObject(start.Text);
                    var uploadUrl = GetJsonString(startJson, "url");
                    if (string.IsNullOrEmpty(uploadUrl))
                        throw new InvalidOperationException("multipart start 未返回 URL。");

                    var upload = WithRetry(uploadType + " part " + partNumber, delegate
                    {
                        CheckCancelled();
                        var response = UploadBytesToUrl(uploadUrl, sized, null, null, cookies);
                        ThrowIfTransientUploadResponse(response, uploadType + " part " + partNumber);
                        return response;
                    });
                    EnsureSuccess(upload, uploadType + " part " + partNumber);
                    var etag = upload.Headers == null ? "" : upload.Headers["ETag"];
                    if (!string.IsNullOrEmpty(etag))
                        etags.Add(etag.Trim('"', '\''));
                    SleepCancelable(1000);
                }
            }

            CheckCancelled();
            var finishBody = new Dictionary<string, object>();
            finishBody["etags"] = etags.ToArray();
            var finish = SendApi("PUT", "file/" + fileId + "/" + versionNumber + "/" + uploadType + "/finish", cookies, finishBody, null);
            EnsureSuccess(finish, uploadType + "/finish");
            Log("[FILE] " + uploadType + " 分块上传完成。");
        }

        void UploadMultipartParallel(string filename, string uploadType, string fileId, int versionNumber, Dictionary<string, string> cookies, int maxParallel)
        {
            CheckCancelled();
            var fileSize = new FileInfo(filename).Length;
            var partSize = GetMultipartPartSize(fileSize);
            var statusResp = SendApi("GET", "file/" + fileId + "/" + versionNumber + "/" + uploadType + "/status", cookies, null, null);
            EnsureSuccess(statusResp, uploadType + "/status");
            var statusJson = ParseJsonObject(statusResp.Text);
            var nextPartNumber = Math.Max(1, GetJsonInt(statusJson, "nextPartNumber", 1));
            var parts = Math.Max(1, (int)Math.Ceiling((double)fileSize / partSize));
            var etagsByPart = new string[parts + 1];
            var existingEtags = GetJsonList(statusJson, "etags");
            if (existingEtags != null)
            {
                for (var i = 0; i < existingEtags.Count && i + 1 < etagsByPart.Length; i++)
                    if (existingEtags[i] != null) etagsByPart[i + 1] = Convert.ToString(existingEtags[i]);
            }

            Log("[FILE] " + uploadType + " 分块大小: " + FormatByteCount(partSize) +
                ", 共 " + parts + " 片, 并行 " + maxParallel + " 片。");

            for (var partNumber = nextPartNumber; partNumber <= parts;)
            {
                CheckCancelled();
                var batch = new List<int>();
                for (var i = 0; i < maxParallel && partNumber <= parts; i++, partNumber++)
                    batch.Add(partNumber);

                var threads = new List<Thread>();
                var errors = new List<Exception>();
                var errorLock = new object();
                var etagLock = new object();

                foreach (var item in batch)
                {
                    var currentPart = item;
                    var thread = new Thread(new ThreadStart(delegate
                    {
                        try
                        {
                            var etag = UploadMultipartPart(filename, uploadType, fileId, versionNumber, currentPart, parts, partSize, fileSize, cookies);
                            lock (etagLock) etagsByPart[currentPart] = etag;
                        }
                        catch (OperationCanceledException ex)
                        {
                            lock (errorLock)
                                errors.Add(ex);
                        }
                        catch (Exception ex)
                        {
                            lock (errorLock)
                                errors.Add(new InvalidOperationException(uploadType + " part " + currentPart + "/" + parts + " 上传失败: " + ex.Message, ex));
                        }
                    }));
                    thread.IsBackground = true;
                    threads.Add(thread);
                    thread.Start();
                }

                foreach (var thread in threads)
                    thread.Join();

                CheckCancelled();
                if (errors.Count > 0)
                    throw errors[0];
            }

            CheckCancelled();
            var etags = new List<object>();
            for (var i = 1; i <= parts; i++)
            {
                if (string.IsNullOrEmpty(etagsByPart[i]))
                    throw new InvalidOperationException(uploadType + " part " + i + "/" + parts + " 未返回 ETag。");
                etags.Add(etagsByPart[i]);
            }

            var finishBody = new Dictionary<string, object>();
            finishBody["etags"] = etags.ToArray();
            var finish = SendApi("PUT", "file/" + fileId + "/" + versionNumber + "/" + uploadType + "/finish", cookies, finishBody, null);
            EnsureSuccess(finish, uploadType + "/finish");
            Log("[FILE] " + uploadType + " 分块上传完成。");
        }

        string UploadMultipartPart(string filename, string uploadType, string fileId, int versionNumber, int partNumber, int parts, int partSize, long fileSize, Dictionary<string, string> cookies)
        {
            CheckCancelled();
            var offset = (long)(partNumber - 1) * partSize;
            var bytesToRead = partNumber < parts ? partSize : (int)(fileSize - offset);
            AcquireMultipartSlot(GetGlobalMultipartCount());
            try
            {
                Log("[FILE] 上传 " + uploadType + " part " + partNumber + "/" + parts + "...");
                var start = SendApi("PUT", "file/" + fileId + "/" + versionNumber + "/" + uploadType + "/start?partNumber=" + partNumber, cookies, null, null);
                EnsureSuccess(start, uploadType + "/start part " + partNumber);
                var startJson = ParseJsonObject(start.Text);
                var uploadUrl = GetJsonString(startJson, "url");
                if (string.IsNullOrEmpty(uploadUrl))
                    throw new InvalidOperationException("multipart start 未返回 URL。");

                var upload = WithRetry(uploadType + " part " + partNumber, delegate
                {
                    CheckCancelled();
                    var response = UploadFileSegmentToUrl(uploadUrl, filename, offset, bytesToRead, cookies);
                    ThrowIfTransientUploadResponse(response, uploadType + " part " + partNumber);
                    return response;
                });
                EnsureSuccess(upload, uploadType + " part " + partNumber);
                var etag = upload.Headers == null ? "" : upload.Headers["ETag"];
                if (string.IsNullOrEmpty(etag))
                    throw new InvalidOperationException("multipart part 未返回 ETag。");
                return etag.Trim('"', '\'');
            }
            finally
            {
                ReleaseMultipartSlot();
            }
        }

        string WaitForFileUrl(string fileId, Dictionary<string, string> cookies)
        {
            string lastUrl = "";
            string lastFileStatus = "";
            string lastSignatureStatus = "";
            const int maxAttempts = 100;
            for (var i = 0; i < maxAttempts; i++)
            {
                CheckCancelled();
                var response = WithRetry("file completion status", delegate
                {
                    var statusResponse = SendApi("GET", "file/" + Uri.EscapeDataString(fileId), cookies, null, null);
                    ThrowIfTransientUploadResponse(statusResponse, "file completion status");
                    return statusResponse;
                });
                EnsureSuccess(response, "file/" + fileId);
                var currentFile = ParseJsonObject(response.Text);
                var latest = GetLatestVersionEntry(currentFile);
                var fileDescriptor = AsDictionary(GetJsonValue(latest, "file"));
                var sigDescriptor = AsDictionary(GetJsonValue(latest, "signature"));
                lastUrl = GetJsonString(fileDescriptor, "url");
                lastFileStatus = GetJsonString(fileDescriptor, "status");
                lastSignatureStatus = GetJsonString(sigDescriptor, "status");

                if (!string.IsNullOrEmpty(lastUrl) &&
                    string.Equals(lastFileStatus, "complete", StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(lastSignatureStatus, "complete", StringComparison.OrdinalIgnoreCase))
                    return lastUrl;

                if (IsTerminalFileStatus(lastFileStatus) || IsTerminalFileStatus(lastSignatureStatus))
                    throw new InvalidOperationException(
                        "上传文件处理失败: file=" + lastFileStatus + ", signature=" + lastSignatureStatus);

                Log("[FILE] 等待处理... file=" + lastFileStatus + ", signature=" + lastSignatureStatus);
                SleepCancelable(GetFileStatusPollDelayMs(i));
            }
            throw new TimeoutException(
                "等待上传文件和签名完成超时: file=" + lastFileStatus +
                ", signature=" + lastSignatureStatus +
                ", urlPresent=" + (!string.IsNullOrEmpty(lastUrl)).ToString().ToLowerInvariant());
        }

        static bool IsTerminalFileStatus(string status)
        {
            return string.Equals(status, "error", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(status, "failed", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(status, "deleted", StringComparison.OrdinalIgnoreCase);
        }

        static int GetFileStatusPollDelayMs(int attempt)
        {
            if (attempt < 3) return 800;
            if (attempt < 6) return 1500;
            return 3000;
        }

        void GenerateSignature(string sourceFilePath, string targetFilePath,
                               out byte[] sourceMd5, out byte[] signatureMd5)
        {
            CheckCancelled();
            using (var source = new FileStream(sourceFilePath, FileMode.Open, FileAccess.Read,
                                               FileShare.Read, UploadBufferBytes, FileOptions.SequentialScan))
            using (var sourceHash = MD5.Create())
            using (var hashingSource = new HashingReadStream(source, sourceHash))
            using (var signature = librsync.net.Librsync.ComputeSignature(hashingSource))
            using (var output = File.Open(targetFilePath, FileMode.Create, FileAccess.Write))
            using (var signatureHash = MD5.Create())
            {
                var buffer = new byte[1024 * 1024];
                int read;
                while ((read = signature.Read(buffer, 0, buffer.Length)) > 0)
                {
                    CheckCancelled();
                    signatureHash.TransformBlock(buffer, 0, read, buffer, 0);
                    output.Write(buffer, 0, read);
                }
                signatureHash.TransformFinalBlock(new byte[0], 0, 0);
                if (hashingSource.HadSeek)
                {
                    sourceMd5 = GetFileMD5(sourceFilePath);
                }
                else
                {
                    sourceHash.TransformFinalBlock(new byte[0], 0, 0);
                    sourceMd5 = sourceHash.Hash;
                }
                signatureMd5 = signatureHash.Hash;
            }
            CheckCancelled();
        }

        void AcquireMultipartSlot(int maxParts)
        {
            lock (_multipartGate)
            {
                CheckCancelled();
                while (_multipartRunning >= maxParts)
                {
                    Monitor.Wait(_multipartGate, 500);
                    CheckCancelled();
                }
                _multipartRunning++;
            }
        }

        static void ReleaseMultipartSlot()
        {
            lock (_multipartGate)
            {
                if (_multipartRunning > 0) _multipartRunning--;
                Monitor.PulseAll(_multipartGate);
            }
        }

        static int GetMultipartPartSize(long fileSize)
        {
            var raw = Environment.GetEnvironmentVariable(MultipartPartSizeMbEnv);
            int mb;
            if (!string.IsNullOrWhiteSpace(raw) &&
                int.TryParse(raw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out mb))
            {
                if (mb < 5) mb = 5;
                if (mb > 100) mb = 100;
                return mb * 1024 * 1024;
            }

            if (fileSize <= 128L * 1024 * 1024) return 16 * 1024 * 1024;
            if (fileSize <= 384L * 1024 * 1024) return 24 * 1024 * 1024;
            if (fileSize <= 768L * 1024 * 1024) return DefaultMultipartPartSize;
            return 48 * 1024 * 1024;
        }

        static int GetParallelMultipartCount(long fileSize)
        {
            var raw = Environment.GetEnvironmentVariable(ParallelMultipartEnv);
            int count;
            if (!string.IsNullOrWhiteSpace(raw) &&
                int.TryParse(raw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out count))
            {
                if (count < 1) count = 1;
                if (count > 12) count = 12;
                return count;
            }

            if (fileSize > 128L * 1024 * 1024) return DefaultParallelMultipartParts;
            return DefaultParallelMultipartParts;
        }

        static int GetGlobalMultipartCount()
        {
            var value = GetEnvInt(GlobalParallelMultipartEnv, DefaultGlobalMultipartParts);
            if (value < 2) return 2;
            if (value > 16) return 16;
            return value;
        }

        HttpResult SendApi(string method, string endpoint, Dictionary<string, string> cookies, object body, string authorization)
        {
            CheckCancelled();
            ConfigureNetwork();
            var url = endpoint.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                ? endpoint : ApiBaseUrl + endpoint.TrimStart('/');

            var json = body == null ? null : NewJson().Serialize(body);
            var bodyBytes = json == null ? null : Encoding.UTF8.GetBytes(json);

            TraceRequest(method, url, body);

            var diagnosticClock = Stopwatch.StartNew();
            var request = (HttpWebRequest)WebRequest.Create(url);
            RegisterActiveRequest(request);
            request.Method = method;
            request.Accept = "application/json";
            request.UserAgent = ApiUserAgent;
            request.AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate;
            request.Timeout = 60000;
            request.ReadWriteTimeout = 60000;
            request.CookieContainer = BuildCookieContainer(cookies);
            request.Headers["X-MacAddress"] = GetOrCreateDeviceId();
            request.Headers["X-SDK-Version"] = SdkVersion;
            request.Headers["X-Platform"] = Platform;
            request.Headers["X-Unity-Version"] = SafeUnityVersion(_activeUnityVersion);
            if (!string.IsNullOrEmpty(authorization))
                request.Headers[HttpRequestHeader.Authorization] = authorization;

            try
            {
                if (bodyBytes != null)
                {
                    CheckCancelled();
                    request.ContentType = "application/json";
                    request.ContentLength = bodyBytes.Length;
                    using (var stream = request.GetRequestStream())
                        stream.Write(bodyBytes, 0, bodyBytes.Length);
                }
                else if (!string.Equals(method, "GET", StringComparison.OrdinalIgnoreCase))
                {
                    request.ContentLength = 0;
                }

                CheckCancelled();
                var result = ReadResponse(request);
                if (cookies != null)
                {
                    bool authUpdated;
                    lock (cookies)
                        authUpdated = AddResponseCookies(result.Headers, cookies);
                    if (authUpdated)
                        PersistAuthCookies(cookies);
                }
                TraceResponse(method, url, result);
                return result;
            }
            catch (Exception ex)
            {
                Log("[HTTP_EXCEPTION] method=" + request.Method + " url=" + SafeUrl(url) + " elapsedMs=" + diagnosticClock.ElapsedMilliseconds + " " + ex.ToString());
                throw;
            }
            finally
            {
                Log("[HTTP_TIMING] method=" + request.Method + " url=" + SafeUrl(url) + " elapsedMs=" + diagnosticClock.ElapsedMilliseconds + " requestBytes=" + request.ContentLength);
                UnregisterActiveRequest(request);
            }
        }

        HttpResult UploadFileToUrl(string url, string filename, string contentType, byte[] contentMd5, Dictionary<string, string> cookies)
        {
            CheckCancelled();
            ConfigureNetwork();
            TraceRequest("PUT", url, null);
            var diagnosticClock = Stopwatch.StartNew();
            var request = (HttpWebRequest)WebRequest.Create(url);
            RegisterActiveRequest(request);
            request.Method = "PUT";
            ApplyUploadHeaders(request, cookies);
            request.Timeout = 60 * 60 * 1000;
            request.ReadWriteTimeout = 60 * 60 * 1000;
            request.AllowWriteStreamBuffering = false;
            request.ContentLength = new FileInfo(filename).Length;
            if (!string.IsNullOrEmpty(contentType)) request.ContentType = contentType;
            if (contentMd5 != null) request.Headers["Content-MD5"] = Convert.ToBase64String(contentMd5);

            try
            {
                using (var input = new FileStream(filename, FileMode.Open, FileAccess.Read,
                                                  FileShare.Read, UploadBufferBytes, FileOptions.SequentialScan))
                using (var output = request.GetRequestStream())
                {
                    var buffer = new byte[UploadBufferBytes];
                    int read;
                    while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        CheckCancelled();
                        output.Write(buffer, 0, read);
                    }
                }
                CheckCancelled();
                var result = ReadResponse(request);
                TraceResponse("PUT", url, result);
                return result;
            }
            catch (Exception ex)
            {
                Log("[HTTP_EXCEPTION] method=" + request.Method + " url=" + SafeUrl(url) + " elapsedMs=" + diagnosticClock.ElapsedMilliseconds + " " + ex.ToString());
                throw;
            }
            finally
            {
                Log("[HTTP_TIMING] method=" + request.Method + " url=" + SafeUrl(url) + " elapsedMs=" + diagnosticClock.ElapsedMilliseconds + " requestBytes=" + request.ContentLength);
                UnregisterActiveRequest(request);
            }
        }

        HttpResult UploadFileSegmentToUrl(string url, string filename, long offset, int length, Dictionary<string, string> cookies)
        {
            CheckCancelled();
            ConfigureNetwork();
            TraceRequest("PUT", url, null);
            var diagnosticClock = Stopwatch.StartNew();
            var request = (HttpWebRequest)WebRequest.Create(url);
            RegisterActiveRequest(request);
            request.Method = "PUT";
            ApplyUploadHeaders(request, cookies);
            request.Timeout = 60 * 60 * 1000;
            request.ReadWriteTimeout = 60 * 60 * 1000;
            request.AllowWriteStreamBuffering = false;
            request.ContentLength = length;

            try
            {
                using (var input = new FileStream(filename, FileMode.Open, FileAccess.Read,
                                                  FileShare.Read, UploadBufferBytes, FileOptions.RandomAccess))
                using (var output = request.GetRequestStream())
                {
                    input.Position = offset;
                    var buffer = new byte[UploadBufferBytes];
                    var remaining = length;
                    while (remaining > 0)
                    {
                        CheckCancelled();
                        var read = input.Read(buffer, 0, Math.Min(buffer.Length, remaining));
                        if (read <= 0)
                            throw new EndOfStreamException("分片读取提前结束。");
                        output.Write(buffer, 0, read);
                        remaining -= read;
                    }
                }
                CheckCancelled();
                var result = ReadResponse(request);
                TraceResponse("PUT", url, result);
                return result;
            }
            catch (Exception ex)
            {
                Log("[HTTP_EXCEPTION] method=" + request.Method + " url=" + SafeUrl(url) + " elapsedMs=" + diagnosticClock.ElapsedMilliseconds + " " + ex.ToString());
                throw;
            }
            finally
            {
                Log("[HTTP_TIMING] method=" + request.Method + " url=" + SafeUrl(url) + " elapsedMs=" + diagnosticClock.ElapsedMilliseconds + " requestBytes=" + request.ContentLength);
                UnregisterActiveRequest(request);
            }
        }

        HttpResult UploadBytesToUrl(string url, byte[] bytes, string contentType, byte[] contentMd5, Dictionary<string, string> cookies)
        {
            CheckCancelled();
            ConfigureNetwork();
            TraceRequest("PUT", url, null);
            var diagnosticClock = Stopwatch.StartNew();
            var request = (HttpWebRequest)WebRequest.Create(url);
            RegisterActiveRequest(request);
            request.Method = "PUT";
            ApplyUploadHeaders(request, cookies);
            request.Timeout = 60 * 60 * 1000;
            request.ReadWriteTimeout = 60 * 60 * 1000;
            request.ContentLength = bytes == null ? 0 : bytes.Length;
            if (!string.IsNullOrEmpty(contentType)) request.ContentType = contentType;
            if (contentMd5 != null) request.Headers["Content-MD5"] = Convert.ToBase64String(contentMd5);

            try
            {
                if (bytes != null && bytes.Length > 0)
                {
                    using (var stream = request.GetRequestStream())
                    {
                        const int chunkSize = 1024 * 1024;
                        for (var offset = 0; offset < bytes.Length; offset += chunkSize)
                        {
                            CheckCancelled();
                            var count = Math.Min(chunkSize, bytes.Length - offset);
                            stream.Write(bytes, offset, count);
                        }
                    }
                }
                CheckCancelled();
                var result = ReadResponse(request);
                TraceResponse("PUT", url, result);
                return result;
            }
            catch (Exception ex)
            {
                Log("[HTTP_EXCEPTION] method=" + request.Method + " url=" + SafeUrl(url) + " elapsedMs=" + diagnosticClock.ElapsedMilliseconds + " " + ex.ToString());
                throw;
            }
            finally
            {
                Log("[HTTP_TIMING] method=" + request.Method + " url=" + SafeUrl(url) + " elapsedMs=" + diagnosticClock.ElapsedMilliseconds + " requestBytes=" + request.ContentLength);
                UnregisterActiveRequest(request);
            }
        }

        void ApplyUploadHeaders(HttpWebRequest request, Dictionary<string, string> cookies)
        {
            var isVrchatHost = request.RequestUri != null &&
                request.RequestUri.Host.EndsWith("vrchat.cloud", StringComparison.OrdinalIgnoreCase);
            if (isVrchatHost)
            {
                request.UserAgent = ApiUserAgent;
                request.Accept = "application/json";
                request.CookieContainer = BuildCookieContainer(cookies);
                request.Headers["X-MacAddress"] = GetOrCreateDeviceId();
                request.Headers["X-SDK-Version"] = SdkVersion;
                request.Headers["X-Platform"] = Platform;
                request.Headers["X-Unity-Version"] = SafeUnityVersion(_activeUnityVersion);
            }
            else
            {
                request.UserAgent = UploadUserAgent;
            }
        }

        static void ThrowIfTransientUploadResponse(HttpResult response, string label)
        {
            if (response == null)
                throw new IOException(label + " 未返回 HTTP 响应。");

            var status = response.StatusCode;
            if (status == 408 || status == 425 || status == 429 || (status >= 500 && status <= 599))
                throw new ApiException(status, response.Text, label);
        }

        void RegisterActiveRequest(HttpWebRequest request)
        {
            if (request == null) return;
            var abortNow = false;
            lock (_cancelLock)
            {
                if (_cancelRequested) abortNow = true;
                else _activeRequests.Add(request);
            }
            if (abortNow)
            {
                try { request.Abort(); } catch { }
                CheckCancelled();
            }
        }

        void UnregisterActiveRequest(HttpWebRequest request)
        {
            if (request == null) return;
            lock (_cancelLock)
                _activeRequests.Remove(request);
        }

        static void ConfigureNetwork()
        {
            try
            {
                ServicePointManager.SecurityProtocol =
                    (SecurityProtocolType)3072 | (SecurityProtocolType)768 | SecurityProtocolType.Tls;
                ServicePointManager.Expect100Continue = false;
                ServicePointManager.DefaultConnectionLimit = Math.Max(ServicePointManager.DefaultConnectionLimit, 96);
                ServicePointManager.CheckCertificateRevocationList = false;
            }
            catch { }
        }

        static string ReadResponseText(HttpWebResponse response)
        {
            using (var stream = response.GetResponseStream())
            {
                if (stream == null) return "";
                using (var reader = new StreamReader(stream, Encoding.UTF8))
                    return reader.ReadToEnd();
            }
        }

        static bool IsSuccess(HttpResult result) { return result.StatusCode >= 200 && result.StatusCode < 300; }

        static void EnsureSuccess(HttpResult result, string label)
        {
            if (!IsSuccess(result))
                throw new ApiException(result.StatusCode, result.Text, label);
        }

        static CookieContainer BuildCookieContainer(Dictionary<string, string> cookies)
        {
            var container = new CookieContainer();
            if (cookies != null)
            {
                var domain = new Uri(ApiBaseUrl).Host;
                lock (cookies)
                {
                    foreach (var kv in cookies)
                    {
                        if (string.IsNullOrEmpty(kv.Value)) continue;
                        try { container.Add(new Cookie(kv.Key, kv.Value, "/", domain)); }
                        catch { }
                    }
                }
            }
            return container;
        }

        static bool AddResponseCookies(WebHeaderCollection headers, Dictionary<string, string> cookies)
        {
            var changed = false;
            if (headers == null || cookies == null) return false;
            var setCookies = headers.GetValues("Set-Cookie");
            if (setCookies == null) return false;
            foreach (var sc in setCookies)
            {
                if (string.IsNullOrEmpty(sc)) continue;
                var firstSegment = sc.Split(';')[0];
                var eq = firstSegment.IndexOf('=');
                if (eq <= 0) continue;
                var name = firstSegment.Substring(0, eq).Trim();
                var value = firstSegment.Substring(eq + 1).Trim();
                if (string.Equals(name, "auth", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(name, "twoFactorAuth", StringComparison.OrdinalIgnoreCase))
                {
                    if (string.IsNullOrEmpty(value)) continue;
                    string previous;
                    if (!cookies.TryGetValue(name, out previous) ||
                        !string.Equals(previous, value, StringComparison.Ordinal))
                    {
                        cookies[name] = value;
                        changed = true;
                    }
                }
            }
            return changed;
        }

        void TraceRequest(string method, string url, object body)
        {
            Log("[API_TRACE] request method=" + method + " url=" + SafeUrl(url) +
                " sdk=" + SdkVersion + " unity=" + SafeUnityVersion(_activeUnityVersion));
            if (body != null)
            {
                var json = NewJson().Serialize(body);
                if (url.IndexOf("/auth/twofactorauth/", StringComparison.OrdinalIgnoreCase) >= 0)
                    json = "{\"code\":\"<redacted>\"}";
                Log("[API_TRACE] request-json=" + json);
            }
        }

        void TraceResponse(string method, string url, HttpResult result)
        {
            Log("[API_TRACE] response method=" + method + " url=" + SafeUrl(url) + " status=" + result.StatusCode);
            if (result.Headers != null)
                foreach (var key in new[] { "Retry-After", "X-Request-Id", "X-Correlation-Id", "CF-Ray", "Content-Type", "ETag" })
                    if (!string.IsNullOrEmpty(result.Headers[key])) Log("[API_TRACE] response-header " + key + "=" + result.Headers[key]);
            if (result.StatusCode >= 400 && !string.IsNullOrEmpty(result.Text))
                Log("[API_ERROR_BODY] " + LimitDiagnosticBody(ProtectDiagnosticText(result.Text), 32768));
        }

        static string SafeUrl(string url) { return ProtectDiagnosticUrl(url); }

        static string JsonShape(object body)
        {
            var dict = body as Dictionary<string, object>;
            if (dict == null) return "{}";
            var sb = new StringBuilder();
            sb.Append("{");
            var first = true;
            foreach (var kv in dict)
            {
                if (!first) sb.Append(",");
                first = false;
                sb.Append(kv.Key).Append(":").Append(TypeName(kv.Value));
            }
            sb.Append("}");
            return sb.ToString();
        }

        static string TypeName(object value)
        {
            if (value == null) return "null";
            if (value is string) return "String";
            if (value is bool) return "Boolean";
            if (value is int || value is long) return "Int";
            if (value is double || value is float) return "Number";
            if (value is IList) return "Array";
            if (value is IDictionary) return "Object";
            return value.GetType().Name;
        }
    }
}
