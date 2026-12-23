using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using SensenovaImageMcp.Tools;
using Xunit;

namespace SensenovaImageMcp.Tests;

/// <summary>
/// Tests for <see cref="ImageTools"/> — validates model selection, payload construction,
/// parameter validation, inline image content, local file saving, async jobs and progress
/// reporting against a mock HTTP transport.
/// </summary>
public class ImageToolsTests : IDisposable
{
    private const string ApiKeyEnvVar = "SENSENOVA_IMAGE_MCP_KEY";
    private const string FakeKey = "TEST_KEY_12345";

    // Minimal bytes with a PNG signature (enough for MIME sniffing).
    private static readonly byte[] PngBytes = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3, 4, 5, 6, 7, 8];

    private static readonly byte[] OtherPngBytes = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 9, 8, 7, 6, 5, 4, 3, 2];

    private static readonly string DefaultModelsJson = ModelsJson(
        ("sensenova-6.8-flash-lite", ["text"]),
        ("sensenova-u1-fast", ["image"]),
        ("sensenova-u1.5-lite", ["image"]),
        ("sensenova-u1.6-lite", ["image"]),
        ("sensenova-u1.6-fast", ["image"]));

    private readonly HttpClient _originalClient = ImageTools.HttpClient;
    private readonly TimeSpan _originalSyncWait = ImageTools.SyncWait;
    private readonly TimeSpan _originalProgressInterval = ImageTools.ProgressInterval;
    private readonly TimeSpan _originalJobTimeout = ImageTools.JobTimeout;
    private readonly TimeSpan _originalJobRetention = ImageTools.JobRetention;
    private string? _tempDir;

    public ImageToolsTests()
    {
        Environment.SetEnvironmentVariable(ApiKeyEnvVar, FakeKey);
        Environment.SetEnvironmentVariable("SENSENOVA_IMAGE_MCP_BASE_URL", null);
        ImageTools.SyncWait = TimeSpan.FromSeconds(5);
        ImageTools.ProgressInterval = TimeSpan.FromSeconds(5);
    }

    public void Dispose()
    {
        ImageTools.HttpClient = _originalClient;
        ImageTools.SyncWait = _originalSyncWait;
        ImageTools.ProgressInterval = _originalProgressInterval;
        ImageTools.JobTimeout = _originalJobTimeout;
        ImageTools.JobRetention = _originalJobRetention;
        Environment.SetEnvironmentVariable("SENSENOVA_IMAGE_MCP_BASE_URL", null);
        Environment.SetEnvironmentVariable(ApiKeyEnvVar, null);
    }

    private string TempDir
    {
        get
        {
            if (_tempDir is null)
            {
                _tempDir = Path.Combine(TestPaths.TempDirectory, "unit-tests", Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(_tempDir);
            }

            return _tempDir;
        }
    }

    // ── helpers ────────────────────────────────────────────────────────

    private static string B64Response(byte[] png, int n = 1, string? revised = null)
    {
        var b64 = Convert.ToBase64String(png);
        var items = Enumerable.Range(0, n).Select(_ =>
        {
            var json = $"{{\"b64_json\":\"{b64}\",\"mime_type\":\"image/png\"";
            if (revised is not null)
            {
                json += $",\"revised_prompt\":\"{revised}\"";
            }
            return json + "}";
        });
        return $"{{\"data\":[{string.Join(",", items)}]}}";
    }

    private static string UrlResponse(params string[] urls)
    {
        var items = urls.Select(u => $"{{\"url\":\"{u}\"}}");
        return $"{{\"data\":[{string.Join(",", items)}]}}";
    }

    private static string GenError(int status, string reason) =>
        $"{{\"error\":{{\"code\":{status},\"message\":\"{reason}\"}}}}";

    private static string ModelsJson(params (string Id, string[] OutputModalities)[] models)
    {
        var items = models.Select(model =>
        {
            var modalities = string.Join(",", model.OutputModalities.Select(m => $"\"{m}\""));
            return $"{{\"id\":\"{model.Id}\",\"name\":\"{model.Id}\",\"output_modalities\":[{modalities}]}}";
        });
        return $"{{\"object\":\"list\",\"data\":[{string.Join(",", items)}]}}";
    }

    private sealed class MockHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _factory;
        private readonly Func<HttpRequestMessage, HttpResponseMessage>? _modelsFactory;

        public MockHandler(
            Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> f,
            Func<HttpRequestMessage, HttpResponseMessage>? modelsFactory = null)
        {
            _factory = f;
            _modelsFactory = modelsFactory;
        }

        public MockHandler(
            Func<HttpRequestMessage, HttpResponseMessage> f,
            Func<HttpRequestMessage, HttpResponseMessage>? modelsFactory = null) :
            this((req, ct) => Task.FromResult(f(req)), modelsFactory)
        {
        }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage req, CancellationToken ct)
        {
            if (req.Method == HttpMethod.Get &&
                req.RequestUri?.AbsolutePath.EndsWith("/models", StringComparison.OrdinalIgnoreCase) == true)
            {
                return Task.FromResult(_modelsFactory?.Invoke(req) ?? OkJson(DefaultModelsJson));
            }
            return _factory(req, ct);
        }
    }

    private static HttpResponseMessage OkJson(string json) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json"),
    };

    private static HttpResponseMessage OkBytes(byte[] bytes, string mime = "image/png")
    {
        var content = new ByteArrayContent(bytes);
        content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(mime);
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
    }

    private static async Task<CallToolResult> RunWithMock(
        HttpClient client,
        Func<Task<CallToolResult>> action)
    {
        ImageTools.HttpClient = client;
        return await action();
    }

    private static string TextOf(CallToolResult result) =>
        string.Join("\n", result.Content.OfType<TextContentBlock>().Select(t => t.Text));

    private static List<ImageContentBlock> ImagesOf(CallToolResult result) =>
        result.Content.OfType<ImageContentBlock>().ToList();

    private static JsonElement Structured(CallToolResult result)
    {
        Assert.NotNull(result.StructuredContent);
        return result.StructuredContent!.Value;
    }

    private static string JobIdOf(CallToolResult result) =>
        Structured(result).GetProperty("jobId").GetString()!;

    private sealed class ProgressRecorder : IProgress<ProgressNotificationValue>
    {
        public List<ProgressNotificationValue> Values { get; } = [];
        public void Report(ProgressNotificationValue value) => Values.Add(value);
    }

    // ── missing API key ────────────────────────────────────────────────

    [Fact]
    public async Task GenerateImage_ReturnsErrorWhenApiKeyMissing()
    {
        Environment.SetEnvironmentVariable(ApiKeyEnvVar, null);
        using var client = new HttpClient(new MockHandler(_ => throw new InvalidOperationException("must not call")));

        var result = await RunWithMock(client, () => ImageTools.GenerateImage("test prompt"));

        Assert.True(result.IsError);
        Assert.Contains(ApiKeyEnvVar, TextOf(result));
    }

    [Fact]
    public async Task EditImage_ReturnsErrorWhenApiKeyMissing()
    {
        Environment.SetEnvironmentVariable(ApiKeyEnvVar, null);
        using var client = new HttpClient(new MockHandler(_ => throw new InvalidOperationException("must not call")));

        var result = await RunWithMock(client, () =>
            ImageTools.EditImage("change bg", image: "https://example.test/in.png"));

        Assert.True(result.IsError);
        Assert.Contains(ApiKeyEnvVar, TextOf(result));
    }

    // ── model list discovery ───────────────────────────────────────────

    [Theory]
    [InlineData(nameof(ImageTools.GenerateImage))]
    [InlineData(nameof(ImageTools.EditImage))]
    public void ToolMethods_DoNotExposeModelParameter(string methodName)
    {
        var method = typeof(ImageTools).GetMethod(methodName);

        Assert.NotNull(method);
        Assert.DoesNotContain(method.GetParameters(), parameter => parameter.Name == "model");
    }

    [Fact]
    public async Task GenerateImage_UsesLatestImageModelFromModelList()
    {
        string? payload = null;
        using var client = new HttpClient(new MockHandler(async (req, ct) =>
        {
            payload = await req.Content!.ReadAsStringAsync(ct);
            return OkJson(B64Response(PngBytes));
        }));

        var result = await RunWithMock(client, () => ImageTools.GenerateImage("red apple"));

        Assert.False(result.IsError);
        Assert.Contains("\"model\":\"sensenova-u1.6-lite\"", payload);
    }

    [Fact]
    public async Task GenerateImage_FetchesModelsAndUsesLatestImageModel()
    {
        var calls = new List<(string Method, string Path, string? Auth)>();
        string? payload = null;
        using var client = new HttpClient(new MockHandler(
            async (req, ct) =>
            {
                calls.Add((req.Method.Method, req.RequestUri!.AbsolutePath,
                    req.Headers.Authorization?.ToString()));
                payload = await req.Content!.ReadAsStringAsync(ct);
                return OkJson(B64Response(PngBytes));
            },
            req =>
            {
                calls.Add(("GET", req.RequestUri!.AbsolutePath,
                    req.Headers.Authorization?.ToString()));
                return OkJson(ModelsJson(
                    ("sensenova-6.8-flash-lite", ["text"]),
                    ("sensenova-u1.6-lite", ["image"]),
                    ("sensenova-u1.7-lite", ["image"]),
                    ("sensenova-u1.6-fast", ["image"])));
            }));

        var result = await RunWithMock(client, () => ImageTools.GenerateImage("newest model"));

        Assert.False(result.IsError);
        Assert.Contains("\"model\":\"sensenova-u1.7-lite\"", payload);
        Assert.Equal("sensenova-u1.7-lite", Structured(result).GetProperty("model").GetString());
        Assert.Equal(2, calls.Count);
        Assert.Equal("/v1/models", calls[0].Path);
        Assert.Equal($"Bearer {FakeKey}", calls[0].Auth);
        Assert.Equal("/v1/images/generations", calls[1].Path);
    }

    [Fact]
    public async Task EditImage_FetchesModelsAndUsesLatestImageModel()
    {
        string? payload = null;
        using var client = new HttpClient(new MockHandler(
            async (req, ct) =>
            {
                payload = await req.Content!.ReadAsStringAsync(ct);
                return OkJson(B64Response(PngBytes));
            },
            _ => OkJson(ModelsJson(
                ("sensenova-u1.5-lite", ["image"]),
                ("sensenova-u1.8-lite", ["image"])))));

        var result = await RunWithMock(client, () =>
            ImageTools.EditImage("edit", image: "https://u.test/in.png"));

        Assert.False(result.IsError);
        Assert.Contains("\"model\":\"sensenova-u1.8-lite\"", payload);
    }

    [Fact]
    public async Task GenerateImage_IgnoresNonImageModelsWhenChoosingLatest()
    {
        string? payload = null;
        using var client = new HttpClient(new MockHandler(
            async (req, ct) =>
            {
                payload = await req.Content!.ReadAsStringAsync(ct);
                return OkJson(B64Response(PngBytes));
            },
            _ => OkJson(ModelsJson(
                ("sensenova-u9.9-lite", ["text"]),
                ("sensenova-u1.5-lite", ["image"]),
                ("sensenova-u1.6-lite", ["image"])))));

        var result = await RunWithMock(client, () => ImageTools.GenerateImage("x"));

        Assert.False(result.IsError);
        Assert.Contains("\"model\":\"sensenova-u1.6-lite\"", payload);
    }

    [Fact]
    public async Task GenerateImage_SameLatestVersionPrefersLiteByDefault()
    {
        string? payload = null;
        using var client = new HttpClient(new MockHandler(
            async (req, ct) =>
            {
                payload = await req.Content!.ReadAsStringAsync(ct);
                return OkJson(B64Response(PngBytes));
            },
            _ => OkJson(ModelsJson(
                ("sensenova-u1.6-fast", ["image"]),
                ("sensenova-u1.6-lite", ["image"])))));

        var result = await RunWithMock(client, () => ImageTools.GenerateImage("x"));

        Assert.False(result.IsError);
        Assert.Contains("\"model\":\"sensenova-u1.6-lite\"", payload);
    }

    [Fact]
    public async Task GenerateImage_DetectsImageModelsByIdWhenModalitiesMissing()
    {
        string? payload = null;
        using var client = new HttpClient(new MockHandler(
            async (req, ct) =>
            {
                payload = await req.Content!.ReadAsStringAsync(ct);
                return OkJson(B64Response(PngBytes));
            },
            _ => OkJson(
                "{\"data\":[{\"id\":\"sensenova-6.8-flash-lite\"}," +
                "{\"id\":\"sensenova-u1.5-lite\"}," +
                "{\"id\":\"sensenova-u1.6-lite\"}," +
                "{\"id\":\"deepseek-v4-flash\"}]}")));

        var result = await RunWithMock(client, () => ImageTools.GenerateImage("x"));

        Assert.False(result.IsError);
        Assert.Contains("\"model\":\"sensenova-u1.6-lite\"", payload);
    }

    [Fact]
    public async Task GenerateImage_ModelListErrorReturnsErrorAndSkipsImageEndpoint()
    {
        var imageCalled = false;
        using var client = new HttpClient(new MockHandler(
            _ =>
            {
                imageCalled = true;
                throw new InvalidOperationException("must not call image endpoint");
            },
            _ => new HttpResponseMessage(HttpStatusCode.Unauthorized)
            {
                Content = new StringContent(GenError(401, "Forbidden")),
            }));

        var result = await RunWithMock(client, () => ImageTools.GenerateImage("test"));

        Assert.True(result.IsError);
        Assert.False(imageCalled);
        Assert.Contains("401", TextOf(result));
        Assert.Contains("listing models", TextOf(result));
    }

    [Fact]
    public async Task GenerateImage_InvalidModelListJsonReturnsError()
    {
        using var client = new HttpClient(new MockHandler(
            _ => throw new InvalidOperationException("must not call"),
            _ => OkJson("not json")));

        var result = await RunWithMock(client, () => ImageTools.GenerateImage("test"));

        Assert.True(result.IsError);
        Assert.Contains("Invalid JSON in the SenseNova model list response", TextOf(result));
    }

    [Fact]
    public async Task GenerateImage_ModelListWithoutImageModelsReturnsError()
    {
        using var client = new HttpClient(new MockHandler(
            _ => throw new InvalidOperationException("must not call"),
            _ => OkJson(ModelsJson(
                ("sensenova-6.8-flash-lite", ["text"]),
                ("deepseek-v4-flash", ["text"])))));

        var result = await RunWithMock(client, () => ImageTools.GenerateImage("test"));

        Assert.True(result.IsError);
        Assert.Contains("does not contain any image generation model", TextOf(result));
    }

    [Fact]
    public async Task GenerateImage_ModelListUsesCustomBaseUrl()
    {
        Environment.SetEnvironmentVariable("SENSENOVA_IMAGE_MCP_BASE_URL", "https://custom.test/v1");
        Uri? modelsUri = null;
        using var client = new HttpClient(new MockHandler(
            _ => OkJson(B64Response(PngBytes)),
            req =>
            {
                modelsUri = req.RequestUri;
                return OkJson(DefaultModelsJson);
            }));

        var result = await RunWithMock(client, () => ImageTools.GenerateImage("x"));

        Assert.False(result.IsError);
        Assert.Equal("https://custom.test/v1/models", modelsUri!.ToString());
    }

    [Fact]
    public async Task EditImage_UsesLatestImageModelFromModelList()
    {
        string? payload = null;
        using var client = new HttpClient(new MockHandler(async (req, ct) =>
        {
            payload = await req.Content!.ReadAsStringAsync(ct);
            return OkJson(B64Response(PngBytes));
        }));

        var result = await RunWithMock(client, () =>
            ImageTools.EditImage("mountains", image: "https://u.test/in.png"));

        Assert.False(result.IsError);
        Assert.Contains("\"model\":\"sensenova-u1.6-lite\"", payload);
    }

    // ── payload fields ─────────────────────────────────────────────────

    [Fact]
    public async Task GenerateImage_PayloadContainsExpectedFields()
    {
        var captured = new List<string>();
        using var client = new HttpClient(new MockHandler(async (req, ct) =>
        {
            captured.Add(await req.Content!.ReadAsStringAsync(ct));
            return OkJson(B64Response(PngBytes));
        }));

        var result = await RunWithMock(client, () =>
            ImageTools.GenerateImage("a sunset over the ocean",
                size: "1920x1088", n: 2, watermark: true, promptExtend: false));

        Assert.False(result.IsError);
        var body = captured[0];
        Assert.Contains("\"model\":\"sensenova-u1.6-lite\"", body);
        Assert.Contains("\"prompt\":\"a sunset over the ocean\"", body);
        Assert.Contains("\"size\":\"1920x1088\"", body);
        Assert.Contains("\"n\":2", body);
        Assert.Contains("\"watermark\":true", body);
        Assert.Contains("\"prompt_extend\":false", body);
        Assert.Contains("\"response_format\":\"b64_json\"", body);
        Assert.Contains("\"output_format\":\"png\"", body);
    }

    [Fact]
    public async Task EditImage_PayloadContainsExpectedFields()
    {
        var captured = new List<string>();
        using var client = new HttpClient(new MockHandler(async (req, ct) =>
        {
            captured.Add(await req.Content!.ReadAsStringAsync(ct));
            return OkJson(B64Response(PngBytes));
        }));

        var result = await RunWithMock(client, () =>
            ImageTools.EditImage("make it greyscale", image: "https://u.test/input.jpg",
                size: "1024x1024", n: 1, watermark: false, promptExtend: true));

        Assert.False(result.IsError);
        var body = captured[0];
        Assert.Contains("\"model\":\"sensenova-u1.6-lite\"", body);
        Assert.Contains("\"prompt\":\"make it greyscale\"", body);
        Assert.Contains("\"images\":[{\"image_url\":\"https://u.test/input.jpg\"}]", body);
        Assert.Contains("\"size\":\"1024x1024\"", body);
        Assert.Contains("\"response_format\":\"b64_json\"", body);
    }

    [Fact]
    public async Task EditImage_DefaultsToAutoSize()
    {
        string? payload = null;
        using var client = new HttpClient(new MockHandler(async (req, ct) =>
        {
            payload = await req.Content!.ReadAsStringAsync(ct);
            return OkJson(B64Response(PngBytes));
        }));

        var result = await RunWithMock(client, () =>
            ImageTools.EditImage("change", image: "https://u.test/in.png"));

        Assert.False(result.IsError);
        Assert.Contains("\"size\":\"auto\"", payload);
    }

    [Fact]
    public async Task EditImage_AcceptsMultipleReferenceImages()
    {
        string? payload = null;
        using var client = new HttpClient(new MockHandler(async (req, ct) =>
        {
            payload = await req.Content!.ReadAsStringAsync(ct);
            return OkJson(B64Response(PngBytes));
        }));

        var result = await RunWithMock(client, () =>
            ImageTools.EditImage("combine these",
                image: "https://u.test/a.png",
                images: ["https://u.test/b.png", "data:image/png;base64,AAAA"]));

        Assert.False(result.IsError);
        using var doc = JsonDocument.Parse(payload!);
        var refs = doc.RootElement.GetProperty("images").EnumerateArray()
            .Select(e => e.GetProperty("image_url").GetString()).ToArray();
        string?[] expected = ["https://u.test/a.png", "https://u.test/b.png", "data:image/png;base64,AAAA"];
        Assert.Equal(expected, refs);
    }

    // ── inline image content and response parsing ──────────────────────

    [Fact]
    public async Task GenerateImage_ReturnsInlineImageContent()
    {
        using var client = new HttpClient(new MockHandler(_ => OkJson(B64Response(PngBytes, n: 2, revised: "a red apple"))));

        var result = await RunWithMock(client, () => ImageTools.GenerateImage("red apple", n: 2));

        Assert.False(result.IsError);
        var images = ImagesOf(result);
        Assert.Equal(2, images.Count);
        Assert.All(images, img =>
        {
            Assert.Equal("image/png", img.MimeType);
            Assert.Equal(PngBytes, img.DecodedData.ToArray());
        });
        var text = TextOf(result);
        Assert.Contains("Generated 2 images", text);
        Assert.Contains("The model drew from this prompt: a red apple", text);
        var structured = Structured(result);
        Assert.Equal("completed", structured.GetProperty("status").GetString());
        Assert.Equal(2, structured.GetProperty("images").GetArrayLength());
    }

    [Fact]
    public async Task GenerateImage_FallsBackToDownloadingUrl()
    {
        var requests = new List<HttpRequestMessage>();
        using var client = new HttpClient(new MockHandler((req, ct) =>
        {
            requests.Add(req);
            return Task.FromResult(req.Method == HttpMethod.Post
                ? OkJson(UrlResponse("https://cdn.test/img.png"))
                : OkBytes(PngBytes));
        }));

        var result = await RunWithMock(client, () => ImageTools.GenerateImage("test"));

        Assert.False(result.IsError);
        Assert.Equal(2, requests.Count);
        var images = ImagesOf(result);
        Assert.Single(images);
        Assert.Equal(PngBytes, images[0].DecodedData.ToArray());
        Assert.Contains("https://cdn.test/img.png", TextOf(result));
    }

    [Fact]
    public async Task GenerateImage_UrlDownloadFailureStillReturnsUrl()
    {
        using var client = new HttpClient(new MockHandler(req => req.Method == HttpMethod.Post
            ? OkJson(UrlResponse("https://cdn.test/img.png"))
            : new HttpResponseMessage(HttpStatusCode.InternalServerError)));

        var result = await RunWithMock(client, () => ImageTools.GenerateImage("test"));

        Assert.False(result.IsError);
        Assert.Empty(ImagesOf(result));
        Assert.Contains("https://cdn.test/img.png", TextOf(result));
        Assert.Contains("could not be downloaded", TextOf(result));
    }

    [Fact]
    public async Task GenerateImage_EmptyDataReturnsError()
    {
        using var client = new HttpClient(new MockHandler(_ => OkJson("{\"data\":[]}")));

        var result = await RunWithMock(client, () => ImageTools.GenerateImage("test"));

        Assert.True(result.IsError);
        Assert.Contains("did not contain any image data", TextOf(result));
    }

    [Fact]
    public async Task GenerateImage_HttpErrorReturnsError()
    {
        using var client = new HttpClient(new MockHandler(_ => new HttpResponseMessage(HttpStatusCode.TooManyRequests)
        {
            Content = new StringContent(GenError(429, "rate limit")),
        }));

        var result = await RunWithMock(client, () => ImageTools.GenerateImage("test"));

        Assert.True(result.IsError);
        Assert.Contains("429", TextOf(result));
        Assert.Contains("rate limit", TextOf(result));
    }

    // ── saving files ───────────────────────────────────────────────────

    [Fact]
    public async Task GenerateImage_SavesToFileAndNeverOverwrites()
    {
        using var client = new HttpClient(new MockHandler((req, ct) =>
        {
            // Return different bytes for the second call.
            var body = req.Content!.ReadAsStringAsync(ct).GetAwaiter().GetResult();
            var bytes = body.Contains("second") ? OtherPngBytes : PngBytes;
            return Task.FromResult(OkJson(B64Response(bytes)));
        }));

        var target = Path.Combine(TempDir, "hero.png");

        var first = await RunWithMock(client, () => ImageTools.GenerateImage("first", path: target));
        Assert.False(first.IsError);
        Assert.Equal(PngBytes, File.ReadAllBytes(target));
        Assert.Equal(target, Structured(first).GetProperty("images")[0].GetProperty("path").GetString());

        var second = await RunWithMock(client, () => ImageTools.GenerateImage("second", path: target));
        Assert.False(second.IsError);
        var secondPath = Path.Combine(TempDir, "hero-1.png");
        Assert.Equal(OtherPngBytes, File.ReadAllBytes(secondPath));
        Assert.Equal(PngBytes, File.ReadAllBytes(target));
        Assert.Contains(secondPath, TextOf(second));
    }

    [Fact]
    public async Task GenerateImage_MultipleImagesAddNumberToFileName()
    {
        using var client = new HttpClient(new MockHandler(_ => OkJson(B64Response(PngBytes, n: 2))));

        var target = Path.Combine(TempDir, "hero.png");
        var result = await RunWithMock(client, () =>
            ImageTools.GenerateImage("two", n: 2, path: target));

        Assert.False(result.IsError);
        Assert.True(File.Exists(Path.Combine(TempDir, "hero-1.png")));
        Assert.True(File.Exists(Path.Combine(TempDir, "hero-2.png")));
        Assert.False(File.Exists(target));
    }

    [Fact]
    public async Task GenerateImage_PathEndingWithSeparatorIsFolder()
    {
        using var client = new HttpClient(new MockHandler(_ => OkJson(B64Response(PngBytes))));

        var folder = Path.Combine(TempDir, "art");
        var result = await RunWithMock(client, () =>
            ImageTools.GenerateImage("one", path: folder + Path.DirectorySeparatorChar));

        Assert.False(result.IsError);
        var saved = Path.Combine(folder, "image-1.png");
        Assert.True(File.Exists(saved));
        Assert.Equal(PngBytes, File.ReadAllBytes(saved));
    }

    [Fact]
    public async Task EditImage_SavesEditedImageToFile()
    {
        using var client = new HttpClient(new MockHandler(_ => OkJson(B64Response(PngBytes))));

        var target = Path.Combine(TempDir, "nested", "edited.png");
        var result = await RunWithMock(client, () =>
            ImageTools.EditImage("edit", image: "https://u.test/in.png", path: target));

        Assert.False(result.IsError);
        Assert.True(File.Exists(target));
        Assert.Equal(PngBytes, File.ReadAllBytes(target));
        Assert.Contains(target, TextOf(result));
    }

    // ── async jobs and generation-result ───────────────────────────────

    [Fact]
    public async Task GenerateImage_ReturnsPendingJobThenGenerationResultCompletes()
    {
        ImageTools.SyncWait = TimeSpan.Zero;
        using var client = new HttpClient(new MockHandler(async (req, ct) =>
        {
            await Task.Delay(200, ct);
            return OkJson(B64Response(PngBytes));
        }));

        var pending = await RunWithMock(client, () => ImageTools.GenerateImage("slow image"));
        Assert.False(pending.IsError);
        var structured = Structured(pending);
        Assert.Equal("pending", structured.GetProperty("status").GetString());
        var jobId = JobIdOf(pending);
        Assert.False(string.IsNullOrWhiteSpace(jobId));
        Assert.Empty(ImagesOf(pending));
        Assert.Contains("generation-result", TextOf(pending));
        Assert.Contains(jobId, TextOf(pending));

        ImageTools.SyncWait = TimeSpan.FromSeconds(5);
        var completed = await ImageTools.GenerationResult(jobId);
        Assert.False(completed.IsError);
        Assert.Equal("completed", Structured(completed).GetProperty("status").GetString());
        Assert.Equal(jobId, JobIdOf(completed));
        Assert.Single(ImagesOf(completed));
        Assert.Equal(PngBytes, ImagesOf(completed)[0].DecodedData.ToArray());

        // Asking again returns the same completed result.
        var again = await ImageTools.GenerationResult(jobId);
        Assert.False(again.IsError);
        Assert.Equal("completed", Structured(again).GetProperty("status").GetString());
    }

    [Fact]
    public async Task GenerationResult_PendingAgainWhenStillRunning()
    {
        ImageTools.SyncWait = TimeSpan.Zero;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var client = new HttpClient(new MockHandler(async (req, ct) =>
        {
            await release.Task.WaitAsync(ct);
            return OkJson(B64Response(PngBytes));
        }));

        var pending = await RunWithMock(client, () => ImageTools.GenerateImage("slow"));
        var jobId = JobIdOf(pending);

        var stillPending = await ImageTools.GenerationResult(jobId);
        Assert.False(stillPending.IsError);
        Assert.Equal("pending", Structured(stillPending).GetProperty("status").GetString());
        Assert.Equal(jobId, JobIdOf(stillPending));

        release.SetResult();
        ImageTools.SyncWait = TimeSpan.FromSeconds(5);
        var completed = await ImageTools.GenerationResult(jobId);
        Assert.False(completed.IsError);
        Assert.Equal("completed", Structured(completed).GetProperty("status").GetString());
        Assert.Single(ImagesOf(completed));
    }

    [Fact]
    public async Task GenerationResult_UnknownIdReturnsError()
    {
        var result = await ImageTools.GenerationResult("does-not-exist");

        Assert.True(result.IsError);
        Assert.Contains("No image generation job found", TextOf(result));
    }

    [Fact]
    public async Task GenerateImage_BackgroundJobErrorIsReturnedFromGenerationResult()
    {
        ImageTools.SyncWait = TimeSpan.Zero;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var client = new HttpClient(new MockHandler(async (req, ct) =>
        {
            await release.Task.WaitAsync(ct);
            return new HttpResponseMessage(HttpStatusCode.TooManyRequests)
            {
                Content = new StringContent(GenError(429, "rate limit")),
            };
        }));

        var pending = await RunWithMock(client, () => ImageTools.GenerateImage("fails later"));
        var jobId = JobIdOf(pending);

        release.SetResult();
        ImageTools.SyncWait = TimeSpan.FromSeconds(5);
        var result = await ImageTools.GenerationResult(jobId);

        Assert.True(result.IsError);
        Assert.Contains("429", TextOf(result));
        Assert.Contains("rate limit", TextOf(result));
    }

    // ── progress notifications ─────────────────────────────────────────

    [Fact]
    public async Task GenerateImage_ReportsProgressWhileWaiting()
    {
        ImageTools.SyncWait = TimeSpan.FromSeconds(5);
        ImageTools.ProgressInterval = TimeSpan.FromMilliseconds(10);
        using var client = new HttpClient(new MockHandler(async (req, ct) =>
        {
            await Task.Delay(120, ct);
            return OkJson(B64Response(PngBytes));
        }));

        var recorder = new ProgressRecorder();
        var result = await RunWithMock(client, () =>
            ImageTools.GenerateImage("slow", progress: recorder));

        Assert.False(result.IsError);
        Assert.Equal("completed", Structured(result).GetProperty("status").GetString());
        Assert.NotEmpty(recorder.Values);
        Assert.All(recorder.Values, v => Assert.Contains("still running", v.Message));
    }

    // ── validation ─────────────────────────────────────────────────────

    [Theory]
    [InlineData(0)]
    [InlineData(5)]
    [InlineData(-1)]
    public async Task GenerateImage_InvalidCountReturnsError(int n)
    {
        using var client = new HttpClient(new MockHandler(_ => throw new InvalidOperationException("must not call")));

        var result = await RunWithMock(client, () => ImageTools.GenerateImage("x", n: n));

        Assert.True(result.IsError);
        Assert.Contains("n must be between 1 and 4", TextOf(result));
    }

    [Theory]
    [InlineData("1000x1000", "multiples of 32")]
    [InlineData("256x256", "between 512 and 4096")]
    [InlineData("5000x1024", "between 512 and 4096")]
    [InlineData("4096x1024", "aspect ratio")]
    [InlineData("1024x3104", "aspect ratio")]
    [InlineData("wide", "Expected WIDTHxHEIGHT")]
    [InlineData("auto", "size must be")]
    public async Task GenerateImage_InvalidSizeReturnsError(string size, string expectedMessage)
    {
        using var client = new HttpClient(new MockHandler(_ => throw new InvalidOperationException("must not call")));

        var result = await RunWithMock(client, () => ImageTools.GenerateImage("x", size: size));

        Assert.True(result.IsError);
        Assert.Contains(expectedMessage, TextOf(result));
    }

    [Theory]
    [InlineData("1024x1024", "1024x1024")]
    [InlineData("1920x1088", "1920x1088")]
    [InlineData("2752x1536", "2752x1536")]
    [InlineData("2k", "2K")]
    [InlineData("4K", "4K")]
    public void NormalizeSize_AcceptsValidSizes(string input, string expected)
    {
        Assert.Equal(expected, ImageTools.NormalizeSize(input, allowAuto: false));
    }

    [Theory]
    [InlineData("auto", true, "auto")]
    [InlineData("AUTO", true, "auto")]
    public void NormalizeSize_AcceptsAutoWhenAllowed(string input, bool allowAuto, string expected)
    {
        Assert.Equal(expected, ImageTools.NormalizeSize(input, allowAuto));
    }

    [Fact]
    public async Task EditImage_RequiresAtLeastOneInputImage()
    {
        using var client = new HttpClient(new MockHandler(_ => throw new InvalidOperationException("must not call")));

        var result = await RunWithMock(client, () => ImageTools.EditImage("change"));

        Assert.True(result.IsError);
        Assert.Contains("at least one input image", TextOf(result));
    }

    [Fact]
    public async Task EditImage_RejectsPlainBase64WithoutPrefix()
    {
        using var client = new HttpClient(new MockHandler(_ => throw new InvalidOperationException("must not call")));

        var result = await RunWithMock(client, () =>
            ImageTools.EditImage("change", image: "iVBORw0KGgoAAAANSUhEUg=="));

        Assert.True(result.IsError);
        Assert.Contains("http(s) URL or a base64 data URI", TextOf(result));
    }

    // ── base URL, headers, content type ────────────────────────────────

    [Fact]
    public async Task GenerateImage_UsesCustomBaseUrl()
    {
        Environment.SetEnvironmentVariable("SENSENOVA_IMAGE_MCP_BASE_URL", "https://custom.test/v1");
        Uri? requestUri = null;
        using var client = new HttpClient(new MockHandler((req, ct) =>
        {
            requestUri = req.RequestUri;
            return Task.FromResult(OkJson(B64Response(PngBytes)));
        }));

        var result = await RunWithMock(client, () => ImageTools.GenerateImage("x"));

        Assert.False(result.IsError);
        Assert.Equal("https://custom.test/v1/images/generations", requestUri!.ToString());
    }

    [Fact]
    public async Task GenerateImage_AuthHeaderAndContentTypeSet()
    {
        string? auth = null;
        string? contentType = null;
        using var client = new HttpClient(new MockHandler((req, ct) =>
        {
            auth = req.Headers.Authorization?.ToString();
            contentType = req.Content?.Headers.ContentType?.MediaType;
            return Task.FromResult(OkJson(B64Response(PngBytes)));
        }));

        var result = await RunWithMock(client, () => ImageTools.GenerateImage("test"));

        Assert.False(result.IsError);
        Assert.Equal($"Bearer {FakeKey}", auth);
        Assert.Equal("application/json", contentType);
    }
}
