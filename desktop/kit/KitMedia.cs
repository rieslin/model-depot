#if NETCOREAPP
#nullable disable
#endif
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using Microsoft.Web.WebView2.Core;

namespace AppBase.Kit
{
    // shell.mediaUrl (design 6.8): each registered file, and nothing else, is served read-only at
    // https://media.<page host>/<token>/<name>, with byte ranges so audio and video can seek.
    sealed class KitMedia
    {
        readonly KitApp app;
        readonly CoreWebView2Environment env;
        readonly string host, pageOrigin;
        readonly Dictionary<string, string> byToken = new Dictionary<string, string>(StringComparer.Ordinal);
        readonly Dictionary<string, string> byPath = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        public KitMedia(KitApp app, CoreWebView2Environment env, CoreWebView2 core, string pageHost)
        {
            this.app = app;
            this.env = env;
            host = "media." + pageHost;
            pageOrigin = "https://" + pageHost;
            core.AddWebResourceRequestedFilter("https://" + host + "/*", CoreWebView2WebResourceContext.All);
            core.WebResourceRequested += OnRequest;
        }

        public string Register(string path)
        {
            if (!byPath.TryGetValue(path, out var token))
            {
                token = Guid.NewGuid().ToString("N");
                byPath[path] = token;
                byToken[token] = path;
            }
            return "https://" + host + "/" + token + "/" + Uri.EscapeDataString(Path.GetFileName(path));
        }

        void OnRequest(object sender, CoreWebView2WebResourceRequestedEventArgs e)
        {
            var uri = new Uri(e.Request.Uri);
            var segments = uri.AbsolutePath.Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length < 1 || !byToken.TryGetValue(segments[0], out var path) || !File.Exists(path))
            {
                e.Response = env.CreateWebResourceResponse(null, 404, "Not Found", "");
                return;
            }
            FileStream file;
            try { file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete); }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                app.Log.Write("media: " + path + ": " + ex.Message);
                e.Response = env.CreateWebResourceResponse(null, 404, "Not Found", "");
                return;
            }
            long length = file.Length;
            app.MediaTypes.TryGetValue(Path.GetExtension(path), out var type);
            var headers = "Content-Type: " + (type ?? "application/octet-stream") + "\r\nAccept-Ranges: bytes\r\nAccess-Control-Allow-Origin: " + pageOrigin;
            var range = e.Request.Headers.Contains("Range") ? e.Request.Headers.GetHeader("Range") : null;
            if (range == null)
            {
                e.Response = env.CreateWebResourceResponse(file, 200, "OK", headers + "\r\nContent-Length: " + length.ToString(CultureInfo.InvariantCulture));
                return;
            }
            if (!ParseRange(range, length, out long start, out long end))
            {
                file.Dispose();
                e.Response = env.CreateWebResourceResponse(null, 416, "Range Not Satisfiable", headers + "\r\nContent-Range: bytes */" + length.ToString(CultureInfo.InvariantCulture));
                return;
            }
            end = Math.Min(end, start + KitData.MediaChunkBytes - 1);   // the player asks for the rest as it plays
            file.Position = start;
            e.Response = env.CreateWebResourceResponse(new Slice(file, end - start + 1), 206, "Partial Content",
                headers + "\r\nContent-Length: " + (end - start + 1).ToString(CultureInfo.InvariantCulture) +
                "\r\nContent-Range: bytes " + start.ToString(CultureInfo.InvariantCulture) + "-" + end.ToString(CultureInfo.InvariantCulture) + "/" + length.ToString(CultureInfo.InvariantCulture));
        }

        // "bytes=a-b", "bytes=a-", "bytes=-n"; one range only.
        static bool ParseRange(string header, long length, out long start, out long end)
        {
            start = end = 0;
            if (!header.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase) || header.IndexOf(',') >= 0 || length == 0) return false;
            var parts = header.Substring(6).Trim().Split('-');
            if (parts.Length != 2) return false;
            var style = NumberStyles.None;
            if (parts[0].Length == 0)
            {
                if (!long.TryParse(parts[1], style, CultureInfo.InvariantCulture, out long suffix) || suffix == 0) return false;
                start = Math.Max(0, length - suffix);
                end = length - 1;
                return true;
            }
            if (!long.TryParse(parts[0], style, CultureInfo.InvariantCulture, out start) || start >= length) return false;
            if (parts[1].Length == 0) { end = length - 1; return true; }
            if (!long.TryParse(parts[1], style, CultureInfo.InvariantCulture, out end) || end < start) return false;
            end = Math.Min(end, length - 1);
            return true;
        }

        // A read-only window onto part of a file, closing the file with it.
        sealed class Slice : Stream
        {
            readonly Stream inner;
            readonly long origin, size;

            public Slice(Stream inner, long size)
            {
                this.inner = inner;
                origin = inner.Position;
                this.size = size;
            }

            public override bool CanRead => true;
            public override bool CanSeek => true;
            public override bool CanWrite => false;
            public override long Length => size;

            public override long Position
            {
                get => inner.Position - origin;
                set => inner.Position = origin + Math.Max(0, Math.Min(value, size));
            }

            public override int Read(byte[] buffer, int offset, int count)
            {
                var left = size - Position;
                if (left <= 0) return 0;
                return inner.Read(buffer, offset, (int)Math.Min(count, left));
            }

            public override long Seek(long offset, SeekOrigin from)
            {
                Position = from == SeekOrigin.Begin ? offset : from == SeekOrigin.Current ? Position + offset : size + offset;
                return Position;
            }

            public override void Flush() { }
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

            protected override void Dispose(bool disposing)
            {
                if (disposing) inner.Dispose();
                base.Dispose(disposing);
            }
        }
    }
}
