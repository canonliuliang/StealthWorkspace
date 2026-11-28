using System.Net.Sockets;
using System.Text;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace StealthWorkspace.Services;

internal sealed partial class BrowserHttpFixture
{
    internal byte[]? VideoBenchmarkBody { get; set; }
    internal const string ResourcePath = "/resource-audit/";
    internal const string ResourceWikiPath = "/wiki/File:ResourceAuditMountain.svg";
    private const string ResourceCookie = "resource_audit_session=fixture";
    private readonly Lazy<Task<byte[]>> _sunsetImage = new(() => CreateSunsetImageAsync(BitmapEncoder.PngEncoderId));
    private readonly Lazy<Task<byte[]>> _nightImage = new(() => CreateSunsetImageAsync(BitmapEncoder.JpegEncoderId));
    private int _slowBytesSent;
    private int _crossOriginCookieSent;
    private int _postExport;
    internal string PostExportObservation => Volatile.Read(ref _postExport) switch
    {
        1 => "GET without fixture session", 2 => "GET with fixture session", 3 => "POST without fixture session",
        4 => "POST with fixture session", _ => "not requested"
    };
    internal int SlowResourceBytesSent => Volatile.Read(ref _slowBytesSent);
    internal bool CrossOriginCookieSent => Volatile.Read(ref _crossOriginCookieSent) != 0;

    // A local synthetic gallery. Each variant has known bytes so that checking
    // the decrypted result can distinguish the original, thumbnail, and error body.
    private async Task<bool> TryServeResourceFixtureAsync(string path, string? cookie, bool isPost, NetworkStream stream)
    {
        string file = path == ResourceWikiPath ? "wiki-file-page" : path[ResourcePath.Length..];
        bool signedIn = (cookie ?? "").Split(';', StringSplitOptions.TrimEntries).Contains(ResourceCookie, StringComparer.Ordinal);
        if (file == "cross.txt" && signedIn) Interlocked.Exchange(ref _crossOriginCookieSent, 1);
        string type = "text/plain; charset=utf-8", status = "200 OK", extra = "";
        byte[] body;
        if (file == "gallery")
        {
            type = "text/html; charset=utf-8";
            extra = $"Set-Cookie: {ResourceCookie}; Path={ResourcePath}; HttpOnly; SameSite=Strict\r\n";
            body = Encoding.UTF8.GetBytes(ResourceGallery.Replace("CROSS_ORIGIN", Address.Replace("127.0.0.1", "localhost")));
        }
        else if (file == "post-attachment")
        {
            Volatile.Write(ref _postExport, 1 + (isPost ? 2 : 0) + (signedIn ? 1 : 0));
            if (signedIn && isPost)
            {
                extra = "Content-Disposition: attachment; filename=account-export.txt\r\n";
                body = "export from signed-in form"u8.ToArray();
            }
            else { status = "403 Forbidden"; body = []; }
        }
        else if (file == "wiki-file-page")
        {
            type = "text/html; charset=utf-8";
            body = Encoding.UTF8.GetBytes("""
                <!doctype html><meta charset="utf-8"><title>File:ResourceAuditMountain.svg</title>
                <nav><a href="/resource-audit/other-photo.jpg">另一张图片</a></nav>
                <div class="fullImageLink" id="file"><a href="/resource-audit/wiki-original.svg">原始文件</a></div>
                """);
        }
        else if (file == "many")
        {
            type = "text/html; charset=utf-8";
            body = Encoding.UTF8.GetBytes("<!doctype html><meta charset=utf-8><title>长列表</title>" +
                string.Concat(Enumerable.Range(0, 320).Select(i => $"<a href='note-{i:D3}.txt'>手记 {i}</a> ")));
        }
        else if (file == "preview-volume")
        {
            type = "text/html; charset=utf-8";
            body = Encoding.UTF8.GetBytes("<!doctype html><meta charset=utf-8><title>缩略图测试</title>" +
                string.Concat(Enumerable.Range(0, 56).Select(i => $"<img width='100' height='64' src='dusk.png?frame={i}' alt='画面 {i}'>")));
        }
        else if (file == "denied-original.svg" || ((file is "alpine-original.svg" or "session-check.txt") && !signedIn))
        {
            status = "403 Forbidden";
            body = "Fixture permission denied"u8.ToArray();
        }
        else if ((file is "retry.txt" or "batch-retry.txt") && CountRequests(path) == 1)
        {
            status = "503 Service Unavailable";
            body = "Fixture temporarily unavailable"u8.ToArray();
        }
        else if (file == "sound-sample")
        {
            type = "audio/wav";
            body = await ResourceBodyAsync("shore.wav");
        }
        else if (file is "journal.txt" or "cancel.txt")
        {
            await SendResourceChunksAsync(stream, await ResourceBodyAsync(file), file == "cancel.txt");
            return true;
        }
        else if (file == "disguised.pdf")
        {
            type = "text/html; charset=utf-8";
            body = "<!doctype html><title>Sign in</title><form>Account</form>"u8.ToArray();
        }
        else
        {
            type = Path.GetExtension(file) switch
            {
                ".svg" => "image/svg+xml", ".png" => "image/png", ".jpg" => "image/jpeg",
                ".webm" => "video/webm", ".gif" => "image/gif", ".csv" => "text/csv", ".wav" => "application/octet-stream", _ => type
            };
            if (file == "attachment") extra = "Content-Disposition: attachment; filename=\"field-attachment.txt\"\r\n";
            body = await ResourceBodyAsync(file);
        }
        var header = Encoding.ASCII.GetBytes($"HTTP/1.1 {status}\r\nContent-Type: {type}\r\nCache-Control: no-store\r\n{extra}Content-Length: {body.Length}\r\nConnection: close\r\n\r\n");
        await stream.WriteAsync(header, _lifetime.Token);
        await stream.WriteAsync(body, _lifetime.Token);
        return true;
    }

    internal async Task<byte[]> ResourceBodyAsync(string name)
    {
        // A 32 × 32 canvas animation encoded with Chromium MediaRecorder (VP8).
        if (name == "benchmark.webm" && VideoBenchmarkBody != null) return VideoBenchmarkBody;
        if (name == "canvas.webm") return Convert.FromBase64String(
            "GkXfo59ChoEBQveBAULygQRC84EIQoKEd2VibUKHgQRChYECGFOAZwEAAAAAAAILEU2bdLlNu4tTq4QV" +
            "SalmU6yBbk27i1OrhBZUrmtTrIGTTbuLU6uEH0O2dVOsgdRNu4xTq4QcU7trU6yCAfnsrgAAAAAAAAAA" +
            "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAVSalmoCrXsYMPQkBEiYRCzJeNTYCG" +
            "Q2hyb21lV0GGQ2hyb21lFlSua7yuuteBAXPFh5jnigoJWg+DgQFV7oEBhoVWX1ZQOOCdsIEguoEgU8CB" +
            "AVWwkFWxgQFVuYECVbqBDVW7gQEfQ7Z1AQAAAAAAARnngQCg0qGlgQAAAFACAJ0BKiAAIAAABwiFhYiZ" +
            "hIgBJBAAPIeeTgD+/7r/QHWhqKam7oEBpaFQAgCdASogACAAAAcIhYWImYSIASQQADyHnk4A/v+6gwCg" +
            "QL+hQJ2BAGYA0QUAABAJIADATrVAfwBpQP8B/ID+A7oD+QF7/+gD/Ad4B/qv8B6wERo3/5AAn3jgAP7/" +
            "r1Ov/a23/+1g9//9pu//wxV3U+3cS/IVAQZZ11kbVRnpkiPEkTaqmJyCRN/SBfkX/8uC25btUDrPDvLy" +
            "vE/LgrEW7axUTw5M2oG/y4LbkY2sOtCmTNqBv/y4KxEY1QVFCm8vK24AdaGZppfugQGlktEBAAAQCSAA" +
            "wADCwX+gAEOAAPuBABxTu2uNu4uzgQC3hveBAfGB1A==");
        if (name == "shore.wav")
        {
            const int sampleCount = 1600, byteCount = sampleCount * sizeof(short), sampleRate = 8000;
            using var buffer = new MemoryStream();
            using var wave = new BinaryWriter(buffer, Encoding.ASCII, leaveOpen: true);
            wave.Write("RIFF"u8); wave.Write(36 + byteCount); wave.Write("WAVE"u8);
            wave.Write("fmt "u8); wave.Write(16); wave.Write((ushort)1); wave.Write((ushort)1);
            wave.Write(sampleRate); wave.Write(sampleRate * sizeof(short)); wave.Write((ushort)sizeof(short)); wave.Write((ushort)16);
            wave.Write("data"u8); wave.Write(byteCount);
            for (int i = 0; i < sampleCount; i++) wave.Write((short)(2400 * Math.Sin(i * 2 * Math.PI * 220 / sampleRate)));
            return buffer.ToArray();
        }
        if (name is "dusk.png" or "same-dusk.png") return await _sunsetImage.Value;
        if (name == "night.jpg") return await _nightImage.Value;
        if (name == "dot.gif") return Convert.FromBase64String("R0lGODlhAQABAIAAAAAAAP///yH5BAEAAAAALAAAAAABAAEAAAIBRAA7");
        if (name is "journal.txt" or "cancel.txt")
        {
            // An odd final length crosses both HTTP reads and two 1 MiB authenticated vault chunks.
            var body = new byte[2 * 1024 * 1024 + 137];
            for (int i = 0; i < body.Length; i++) body[i] = (byte)('!' + (i + i / 1531) % 92);
            Encoding.ASCII.GetBytes("resource-fixture-" + name).CopyTo(body, 0);
            return body;
        }
        if (name.EndsWith(".svg", StringComparison.Ordinal))
        {
            int width = name switch { "alpine-original.svg" => 1920, "wiki-original.svg" => 1600, _ => 480 };
            string picture = name switch
            {
                "alpine-preview.svg" or "alpine-original.svg" => """
                    <rect width="480" height="300" fill="#d7e1d9"/><circle cx="369" cy="63" r="30" fill="#fee8ab"/>
                    <path d="M0 217 117 96 173 153 260 58 384 193 430 152 480 195V300H0" fill="#55796e"/>
                    <path d="m214 111 46-53 55 60-36-19-18 9-18-13z" fill="#f7faf0"/>
                    <path d="M0 220Q160 188 305 223T480 218v82H0" fill="#80aaa0"/>
                    <path d="m270 235 57-4-12 10h-36z" fill="#344f49"/>
                    """,
                "harbor-preview.svg" => """
                    <rect width="480" height="300" fill="#ecd1ad"/><rect y="154" width="480" height="146" fill="#6a9097"/>
                    <circle cx="112" cy="82" r="37" fill="#de835b"/><path d="m220 192 45-75v75z" fill="#f8e8ca"/>
                    <path d="m272 138 29 54h-29z" fill="#ca7259"/><path d="m202 198 109-2-22 15h-68z" fill="#384e53"/>
                    <path d="M0 251q76-26 170 0t174-2 136-6" fill="none" stroke="#b4d1cb" stroke-width="5"/>
                    """,
                "wiki-preview.svg" or "wiki-original.svg" => """
                    <rect width="480" height="300" fill="#b6ced1"/><circle cx="366" cy="65" r="31" fill="#fff2cb"/>
                    <path d="M0 244 118 89 164 147 227 68 353 198 407 132 480 222v78H0" fill="#405d74"/>
                    <path d="m178 125 49-57 65 67-51-30-16 15-19-16z" fill="#f0efe5"/>
                    <path d="M0 217q137-64 264 10t216-10v83H0" fill="#718f71"/>
                    """,
                _ => """
                    <rect width="480" height="300" fill="#e5b59c"/><rect x="75" y="60" width="220" height="240" fill="#cc806d"/>
                    <path d="M102 300V168a65 65 0 0 1 130 0v132" fill="#795a62"/><path d="M171 300v-38h46v-37h49v-38h49v-37h49v-38h49v188" fill="#f4d3ab"/>
                    <path d="M288 0h192v39L288 161z" fill="#e9c8b3"/>
                    """
            };
            return Encoding.UTF8.GetBytes($"<svg xmlns='http://www.w3.org/2000/svg' width='{width}' height='{width * 5 / 8}' viewBox='0 0 480 300'>{picture}</svg>");
        }
        return Encoding.UTF8.GetBytes($"Private resource fixture\n{name}\n");
    }

    private async Task SendResourceChunksAsync(NetworkStream stream, byte[] body, bool slow)
    {
        await stream.WriteAsync("HTTP/1.1 200 OK\r\nContent-Type: text/plain\r\nCache-Control: no-store\r\nTransfer-Encoding: chunked\r\nConnection: close\r\n\r\n"u8.ToArray(), _lifetime.Token);
        for (int offset = 0; offset < body.Length;)
        {
            int count = Math.Min(32749, body.Length - offset);
            await stream.WriteAsync(Encoding.ASCII.GetBytes($"{count:X}\r\n"), _lifetime.Token);
            await stream.WriteAsync(body.AsMemory(offset, count), _lifetime.Token);
            await stream.WriteAsync("\r\n"u8.ToArray(), _lifetime.Token);
            offset += count;
            if (slow)
            {
                Volatile.Write(ref _slowBytesSent, offset);
                await Task.Delay(65, _lifetime.Token);
            }
        }
        await stream.WriteAsync("0\r\n\r\n"u8.ToArray(), _lifetime.Token);
    }

    private static async Task<byte[]> CreateSunsetImageAsync(Guid encoderId)
    {
        const int width = 352, height = 224;
        bool night = encoderId == BitmapEncoder.JpegEncoderId;
        var pixels = new byte[width * height * 4];
        for (int y = 0; y < height; y++)
        for (int x = 0; x < width; x++)
        {
            int offset = 4 * (y * width + x);
            double horizon = .52 + .14 * Math.Sin(x * .018) - .065 * Math.Cos(x * .045);
            double t = y / (double)height;
            bool sun = (x - 253) * (x - 253) + (y - 55) * (y - 55) < 26 * 26;
            (int r, int g, int b) color;
            if (t >= .74) color = ((int)(50 + 22 * Math.Sin(y * .25)), night ? 81 : 102, night ? 106 : 100);
            else if (t >= horizon) color = night ? (49, 64, 91) : (109, 138, 128);
            else if (sun) color = (251, 227, 172);
            else color = night ? ((int)(39 + 98 * t), (int)(46 + 69 * t), (int)(85 + 66 * t))
                : ((int)(218 + 29 * t), (int)(162 + 49 * t), (int)(141 + 17 * t));
            pixels[offset] = (byte)color.b; pixels[offset + 1] = (byte)color.g; pixels[offset + 2] = (byte)color.r;
            pixels[offset + 3] = 255;
        }
        using var memory = new InMemoryRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(encoderId, memory);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore, width, height, 96, 96, pixels);
        await encoder.FlushAsync();
        memory.Seek(0);
        using var reader = new DataReader(memory);
        var bytes = new byte[(int)memory.Size];
        await reader.LoadAsync((uint)bytes.Length);
        reader.ReadBytes(bytes);
        return bytes;
    }

    private const string ResourceGallery = """
        <!doctype html><html lang="zh"><meta charset="utf-8"><title>湖岸手记 · 采集图册</title>
        <style>
        *{box-sizing:border-box}body{margin:0 auto;padding:30px 5%;max-width:1150px;background:#f4f1ea;color:#2c403a;font:15px system-ui}
        h1{margin:0 0 5px;font:600 clamp(27px,4vw,48px) Georgia,serif}p{margin:.4em 0 1.2em}main{display:grid;grid-template-columns:repeat(auto-fit,minmax(165px,1fr));gap:14px}
        figure{margin:0;background:#fffaf2;border-radius:7px;overflow:hidden}figure img,.facade{width:100%;aspect-ratio:8/5;object-fit:cover;display:block}
        figcaption{padding:8px 10px}.facade{background:center/cover url('courtyard.svg')}nav{display:flex;flex-wrap:wrap;gap:9px 18px;margin:1.25em 0}
        a,button{color:#325d61}button{padding:5px 12px}footer{font-size:13px}
        </style>
        <h1>湖岸手记</h1><p>一组山野与海港的色彩习作</p>
        <main><figure><a href="alpine-original.svg?edition=private-fixture"><img src="alpine-preview.svg" alt="雪山与湖上的小船"></a><figcaption>山间早晨</figcaption></figure>
        <figure><img src="harbor-preview.svg" data-original="denied-original.svg" alt="海港日落"><figcaption>风帆归港</figcaption></figure>
        <figure><img src="dusk.png" alt="日落山岭"><figcaption>日落山岭</figcaption></figure>
        <figure><img src="night.jpg" alt="蓝调月光"><figcaption>月升之后</figcaption></figure>
        <figure><a href="/wiki/File:ResourceAuditMountain.svg"><img src="wiki-preview.svg" alt="山脊素描"></a><figcaption>山脊素描</figcaption></figure>
        <figure><div class="facade"></div><figcaption>巷口的光影</figcaption></figure></main>
        <nav><a href="journal.txt">湖岸手记全文</a><a href="same-dusk.png">另一地址的日落图片</a><a href="attachment">下载随行手记</a>
        <button id="next" onclick="if(!document.getElementById('new-note')){const a=document.createElement('a');a.id='new-note';a.href='late.csv';a.textContent='新添的观测记录';this.after(a)}">载入下一篇</button></nav>
        <footer><a href="cancel.txt">潮汐长表</a> · <a href="retry.txt">校订手记</a> · <a href="batch-retry.txt">校对附记</a> · <a href="disguised.pdf">限阅手记</a> ·
        <a href="CROSS_ORIGIN/resource-audit/cross.txt">外站手记</a><img width="1" height="1" alt="" src="dot.gif"></footer>
        <video controlslist="nodownload" preload="none" src="opt-out.mp4" hidden></video>
        </html>
        """;
}
