using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace SensenovaImageMcp.Tools;

/// <summary>
/// SenseNova image generation and editing tools backed by the OpenAI-compatible
/// <c>https://token.sensenova.cn/v1</c> API.
/// </summary>
[McpServerToolType]
public class ImageTools
{
    private const string DefaultBaseUrl = "https://token.sensenova.cn/v1";

    /// <summary>Environment variable that provides the SenseNova API key.</summary>
    public const string ApiKeyEnvVar = "SENSENOVA_IMAGE_MCP_KEY";

    /// <summary>Maximum number of images a single call may produce.</summary>
    public const int MaxImages = 4;

    /// <summary>Images larger than this are not embedded as MCP image content.</summary>
    public const int MaxInlineBytes = 5 * 1024 * 1024;

    private static readonly Regex SizePattern = new(@"^(\d+)[xX](\d+)$", RegexOptions.Compiled);

    private static readonly Regex ImageModelIdPattern = new(
        @"^sensenova-(?:u\d|image)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ImageModelVersionPattern = new(
        @"^sensenova-u(?<version>\d+(?:\.\d+)*)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly ConcurrentDictionary<string, ImageJob> Jobs = new();

    private static readonly object SaveLock = new();

    private static long _jobSeq;

    /// <summary>HTTP client used for SenseNova API calls. Exposed for unit testing.</summary>
    internal static HttpClient HttpClient = CreateHttpClient();

    /// <summary>
    /// How long a tool call waits for a job before returning a job id to poll with
    /// <c>generation-result</c>. Configurable through <c>SENSENOVA_IMAGE_MCP_WAIT_SECONDS</c>.
    /// </summary>
    internal static TimeSpan SyncWait = ReadSyncWait();

    /// <summary>How often progress notifications are sent while waiting for a job.</summary>
    internal static TimeSpan ProgressInterval = TimeSpan.FromSeconds(5);

    /// <summary>How long a job may keep running in the background.</summary>
    internal static TimeSpan JobTimeout = TimeSpan.FromMinutes(15);

    /// <summary>How long a finished job stays available to <c>generation-result</c>.</summary>
    internal static TimeSpan JobRetention = TimeSpan.FromHours(1);

    private static HttpClient CreateHttpClient()
    {
        var handler = new HttpClientHandler { AllowAutoRedirect = true };
        return new HttpClient(handler) { Timeout = TimeSpan.FromMinutes(5) };
    }

    private static TimeSpan ReadSyncWait()
    {
        var raw = Environment.GetEnvironmentVariable("SENSENOVA_IMAGE_MCP_WAIT_SECONDS");
        if (double.TryParse(raw, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var seconds) &&
            seconds >= 0 && seconds <= 600)
        {
            return TimeSpan.FromSeconds(seconds);
        }
        return TimeSpan.FromSeconds(20);
    }

    /// <summary>
    /// Generates one or more images from a text prompt using SenseNova. The generated images are
    /// returned inline as MCP image content (when not too large) and, when a <paramref name="path"/>
    /// is given, saved to disk. If the image is not ready within about 20 seconds the call returns
    /// a job id to wait on with <c>generation-result</c>.
    /// </summary>
    [McpServerTool(
        Name = "generate-image",
        Title = "Generate image with SenseNova",
        OpenWorld = true,
        ReadOnly = false)]
    [Description(
        "Generates an image from a text description using SenseNova. The image is returned inline " +
        "in the answer and, when path is given, saved as a file. If it is not ready within about 20 " +
        "seconds, the answer is a job id to wait on with generation-result instead. Write a detailed " +
        "prompt: subject, style, composition, colours, any text to render exactly.")]
    public static async Task<CallToolResult> GenerateImage(
        [Description("Detailed text description of the image to generate.")] string prompt,
        [Description("Dimensions of the generated image as WIDTHxHEIGHT (e.g. '1024x1024'), or " +
            "'2K'/'4K'. Width and height must be multiples of 32 between 512 and 4096, with an " +
            "aspect ratio of at most 3:1.")]
        string size = "1024x1024",
        [Description("Number of images to generate, from 1 to 4. Defaults to 1.")] int n = 1,
        [Description("Whether to add a watermark. Weakens free-tier beta quota usage.")] bool watermark = false,
        [Description("Whether to auto-extend/optimize the prompt. Defaults to true.")] bool promptExtend = true,
        [Description("Optional place to save the image: a file (e.g. 'assets/hero.png') or a folder, " +
            "relative to the current directory or absolute. With n > 1 a number is added to the name. " +
            "An existing file is never overwritten.")]
        string? path = null,
        IProgress<ProgressNotificationValue>? progress = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var normalizedPrompt = RequirePrompt(prompt);
            var normalizedSize = NormalizeSize(size, allowAuto: false);
            ValidateCount(n);
            var resolvedPath = ResolveSavePath(path);
            var normalizedModel = await ResolveLatestImageModelAsync(cancellationToken);

            var payload = new JsonObject
            {
                ["model"] = normalizedModel,
                ["prompt"] = normalizedPrompt,
                ["size"] = normalizedSize,
                ["n"] = n,
                ["response_format"] = "b64_json",
                ["output_format"] = "png",
                ["watermark"] = watermark,
                ["prompt_extend"] = promptExtend,
            };

            var job = StartJob("generate-image", normalizedModel, resolvedPath,
                ct => CallSenseNovaAsync("/images/generations", payload, ct));

            return await AwaitJobAsync(job, progress, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return ErrorResult(ex.Message);
        }
    }

    /// <summary>
    /// Edits one or more existing images from a text instruction using SenseNova. Input images may
    /// be given as an http(s) URL or a base64 data URI. The edited image(s) are returned inline as
    /// MCP image content (when not too large) and, when a <paramref name="path"/> is given, saved to
    /// disk. If the image is not ready within about 20 seconds the call returns a job id to wait on
    /// with <c>generation-result</c>.
    /// </summary>
    [McpServerTool(
        Name = "edit-image",
        Title = "Edit an image with SenseNova",
        OpenWorld = true,
        ReadOnly = false)]
    [Description(
        "Edits one or more existing images based on a text instruction using SenseNova. Pass input " +
        "images as http(s) URLs or base64 data URIs (data:image/png;base64,...), either in 'image' " +
        "(single) or 'images' (one or more references). The edited image is returned inline in the " +
        "answer and, when path is given, saved as a file. If it is not ready within about 20 seconds " +
        "the answer is a job id to wait on with generation-result instead.")]
    public static async Task<CallToolResult> EditImage(
        [Description("Instruction describing how to change the input image(s), e.g. change the " +
            "background to mountains.")]
        string prompt,
        [Description("A single input image: an http(s) URL or a base64 data URI " +
            "(data:image/png;base64,...). Use together with or instead of 'images'.")]
        string? image = null,
        [Description("One or more input images to edit, combine or draw from: http(s) URLs or base64 " +
            "data URIs (data:image/png;base64,...).")]
        string[]? images = null,
        [Description("Output dimensions as WIDTHxHEIGHT (e.g. '1024x1024'), '2K'/'4K', or 'auto' to " +
            "keep the model's default. Width and height must be multiples of 32 between 512 and 4096, " +
            "with an aspect ratio of at most 3:1.")]
        string size = "auto",
        [Description("Number of images to produce, from 1 to 4. Defaults to 1.")] int n = 1,
        [Description("Whether to add a watermark.")] bool watermark = false,
        [Description("Whether to auto-extend/optimize the prompt. Defaults to true.")] bool promptExtend = true,
        [Description("Optional place to save the image: a file (e.g. 'assets/edited.png') or a folder, " +
            "relative to the current directory or absolute. With n > 1 a number is added to the name. " +
            "An existing file is never overwritten.")]
        string? path = null,
        IProgress<ProgressNotificationValue>? progress = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var normalizedPrompt = RequirePrompt(prompt);
            var normalizedSize = NormalizeSize(size, allowAuto: true);
            ValidateCount(n);
            var refs = CollectReferenceImages(image, images);
            var resolvedPath = ResolveSavePath(path);
            var normalizedModel = await ResolveLatestImageModelAsync(cancellationToken);

            var imageArray = new JsonArray();
            foreach (var reference in refs)
            {
                imageArray.Add(new JsonObject { ["image_url"] = reference });
            }

            var payload = new JsonObject
            {
                ["model"] = normalizedModel,
                ["images"] = imageArray,
                ["prompt"] = normalizedPrompt,
                ["size"] = normalizedSize,
                ["n"] = n,
                ["response_format"] = "b64_json",
                ["watermark"] = watermark,
                ["prompt_extend"] = promptExtend,
            };

            var job = StartJob("edit-image", normalizedModel, resolvedPath,
                ct => CallSenseNovaAsync("/images/edits", payload, ct));

            return await AwaitJobAsync(job, progress, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return ErrorResult(ex.Message);
        }
    }

    /// <summary>
    /// Waits for a job started by <c>generate-image</c> or <c>edit-image</c> and returns its result.
    /// </summary>
    [McpServerTool(
        Name = "generation-result",
        Title = "Get image generation result",
        OpenWorld = false,
        ReadOnly = true)]
    [Description(
        "Waits for an image that generate-image or edit-image said is still being made, by the " +
        "job id it returned, and retrieves it. Answers within about 20 seconds: if it is still not " +
        "ready, call this again with the same id (do not generate it again).")]
    public static async Task<CallToolResult> GenerationResult(
        [Description("The job id that generate-image or edit-image answered with.")] string id,
        IProgress<ProgressNotificationValue>? progress = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(id))
            {
                throw new ArgumentException("id is required.");
            }

            PruneExpiredJobs();
            if (!Jobs.TryGetValue(id.Trim(), out var job))
            {
                return ErrorResult(
                    $"No image generation job found with id '{id}'. It may have expired " +
                    $"(finished jobs are kept for {JobRetention.TotalMinutes:0} minutes).");
            }

            return await AwaitJobAsync(job, progress, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return ErrorResult(ex.Message);
        }
    }

    // ── job handling ───────────────────────────────────────────────────

    private sealed class ImageJob
    {
        public required string Id { get; init; }
        public required string Tool { get; init; }
        public required string Model { get; init; }
        public required DateTimeOffset StartedAt { get; init; }
        public required Task<JobOutcome> Task { get; init; }
    }

    private sealed record JobOutcome(IReadOnlyList<GeneratedImage>? Images, string? Error);

    private static ImageJob StartJob(
        string tool,
        string model,
        string? resolvedPath,
        Func<CancellationToken, Task<IReadOnlyList<GeneratedImage>>> work)
    {
        PruneExpiredJobs();

        var id = $"{tool}-{Environment.ProcessId}-{Interlocked.Increment(ref _jobSeq)}";
        var timeout = JobTimeout;

        var task = Task.Run(async () =>
        {
            using var cts = new CancellationTokenSource(timeout);
            try
            {
                var images = await work(cts.Token);
                if (resolvedPath is not null)
                {
                    SaveImages(images, resolvedPath);
                }
                return new JobOutcome(images, null);
            }
            catch (OperationCanceledException) when (cts.IsCancellationRequested)
            {
                return new JobOutcome(null,
                    $"The image generation timed out after {timeout.TotalMinutes:0.#} minutes.");
            }
            catch (Exception ex)
            {
                return new JobOutcome(null, ex.Message);
            }
        });

        var job = new ImageJob
        {
            Id = id,
            Tool = tool,
            Model = model,
            StartedAt = DateTimeOffset.UtcNow,
            Task = task,
        };
        Jobs[id] = job;
        return job;
    }

    private static async Task<CallToolResult> AwaitJobAsync(
        ImageJob job,
        IProgress<ProgressNotificationValue>? progress,
        CancellationToken cancellationToken)
    {
        var outcome = await WaitForOutcomeAsync(job, SyncWait, progress, cancellationToken);
        if (outcome is null)
        {
            return PendingResult(job);
        }
        if (outcome.Error is not null)
        {
            return ErrorResult($"Image generation failed (job id: {job.Id}): {outcome.Error}");
        }
        return CompletedResult(job, outcome.Images!);
    }

    private static async Task<JobOutcome?> WaitForOutcomeAsync(
        ImageJob job,
        TimeSpan timeout,
        IProgress<ProgressNotificationValue>? progress,
        CancellationToken cancellationToken)
    {
        if (job.Task.IsCompleted)
        {
            return await job.Task;
        }
        if (timeout <= TimeSpan.Zero)
        {
            return null;
        }

        var stopwatch = Stopwatch.StartNew();
        var interval = ProgressInterval > TimeSpan.Zero ? ProgressInterval : TimeSpan.FromSeconds(5);

        while (true)
        {
            var remaining = timeout - stopwatch.Elapsed;
            if (remaining <= TimeSpan.Zero)
            {
                return job.Task.IsCompleted ? await job.Task : null;
            }

            var slice = remaining < interval ? remaining : interval;
            var completed = await Task.WhenAny(job.Task, Task.Delay(slice, cancellationToken));
            if (completed == job.Task)
            {
                return await job.Task;
            }

            progress?.Report(new ProgressNotificationValue
            {
                Progress = (float)stopwatch.Elapsed.TotalSeconds,
                Message = $"{job.Tool} is still running (job id {job.Id}).",
            });
        }
    }

    private static void PruneExpiredJobs()
    {
        var cutoff = DateTimeOffset.UtcNow - JobRetention;
        foreach (var (id, job) in Jobs)
        {
            if (job.StartedAt < cutoff && job.Task.IsCompleted)
            {
                Jobs.TryRemove(id, out _);
            }
        }
    }

    // ── result building ────────────────────────────────────────────────

    private static CallToolResult PendingResult(ImageJob job)
    {
        var text =
            $"The {job.Tool} job is still running (job id: {job.Id}). Do not start it again: " +
            $"call generation-result with id \"{job.Id}\" to wait for and retrieve the result.";

        return new CallToolResult
        {
            IsError = false,
            Content = [new TextContentBlock { Text = text }],
            StructuredContent = JsonSerializer.SerializeToElement(new
            {
                status = "pending",
                jobId = job.Id,
                tool = job.Tool,
                model = job.Model,
            }),
        };
    }

    private static CallToolResult CompletedResult(ImageJob job, IReadOnlyList<GeneratedImage> images)
    {
        var text = new StringBuilder();
        text.Append(images.Count == 1
            ? $"Generated 1 image with {job.Model} (job id: {job.Id})."
            : $"Generated {images.Count} images with {job.Model} (job id: {job.Id}).");
        text.AppendLine();

        var content = new List<ContentBlock>();
        var inlineCount = 0;
        var notes = new List<string>();
        string? revisedPrompt = null;

        for (var i = 0; i < images.Count; i++)
        {
            var image = images[i];
            text.AppendLine();
            text.AppendLine($"Image {i + 1}:");
            if (image.SavedPath is not null)
            {
                text.AppendLine($"- Saved to: {image.SavedPath}");
            }
            if (image.Url is not null)
            {
                text.AppendLine($"- URL (valid for 24 hours): {image.Url}");
            }
            if (image.Bytes is null)
            {
                notes.Add($"Image {i + 1} could not be downloaded or saved; use its URL if one is listed.");
            }
            else if (image.Bytes.Length <= MaxInlineBytes)
            {
                inlineCount++;
                content.Add(ImageContentBlock.FromBytes(image.Bytes, image.MimeType));
            }
            else
            {
                notes.Add(
                    $"Image {i + 1} is {image.Bytes.Length / (1024.0 * 1024.0):0.#} MB, over the " +
                    $"{MaxInlineBytes / (1024 * 1024)} MB inline limit, so only its URL/path is given.");
            }
            revisedPrompt ??= image.RevisedPrompt;
        }

        if (inlineCount > 0)
        {
            text.AppendLine();
            text.Append(inlineCount == 1
                ? "The image is attached in this answer."
                : "The images are attached in this answer.");
        }
        foreach (var note in notes)
        {
            text.AppendLine();
            text.Append(note);
        }
        if (!string.IsNullOrWhiteSpace(revisedPrompt))
        {
            text.AppendLine();
            text.Append($"The model drew from this prompt: {revisedPrompt}");
        }

        content.Insert(0, new TextContentBlock { Text = text.ToString() });

        return new CallToolResult
        {
            IsError = false,
            Content = content,
            StructuredContent = JsonSerializer.SerializeToElement(new
            {
                status = "completed",
                jobId = job.Id,
                tool = job.Tool,
                model = job.Model,
                images = images.Select(image => new
                {
                    url = image.Url,
                    path = image.SavedPath,
                    mimeType = image.MimeType,
                    revisedPrompt = image.RevisedPrompt,
                }).ToArray(),
            }),
        };
    }

    private static CallToolResult ErrorResult(string message) =>
        new()
        {
            IsError = true,
            Content = [new TextContentBlock { Text = message }],
        };

    // ── SenseNova API ──────────────────────────────────────────────────

    internal sealed record SenseNovaModel(string Id, IReadOnlyList<string>? OutputModalities);

    private static string GetApiKey()
    {
        var apiKey = Environment.GetEnvironmentVariable(ApiKeyEnvVar);
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            throw new InvalidOperationException(
                $"The environment variable {ApiKeyEnvVar} is not set. Provide a SenseNova API key.");
        }
        return apiKey.Trim();
    }

    private static string GetBaseUrl()
    {
        var baseUrl = Environment.GetEnvironmentVariable("SENSENOVA_IMAGE_MCP_BASE_URL");
        return string.IsNullOrWhiteSpace(baseUrl)
            ? DefaultBaseUrl
            : baseUrl.Trim().TrimEnd('/');
    }

    internal static List<SenseNovaModel> ParseModelList(string body)
    {
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        var models = new List<SenseNovaModel>();

        JsonElement data;
        if (root.ValueKind == JsonValueKind.Array)
        {
            data = root;
        }
        else if (root.ValueKind == JsonValueKind.Object &&
                 root.TryGetProperty("data", out var dataElement) &&
                 dataElement.ValueKind == JsonValueKind.Array)
        {
            data = dataElement;
        }
        else
        {
            return models;
        }

        foreach (var item in data.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var id = TryGetString(item, "id");
            if (string.IsNullOrWhiteSpace(id))
            {
                continue;
            }

            List<string>? modalities = null;
            if (item.TryGetProperty("output_modalities", out var output) &&
                output.ValueKind == JsonValueKind.Array)
            {
                modalities = output.EnumerateArray()
                    .Where(e => e.ValueKind == JsonValueKind.String)
                    .Select(e => e.GetString()!)
                    .Where(s => !string.IsNullOrWhiteSpace(s))
                    .ToList();
            }

            models.Add(new SenseNovaModel(id.Trim(), modalities));
        }

        return models;
    }

    internal static bool IsImageModel(SenseNovaModel model)
    {
        if (model.OutputModalities is { Count: > 0 })
        {
            return model.OutputModalities.Any(m =>
                m.Equals("image", StringComparison.OrdinalIgnoreCase));
        }
        return ImageModelIdPattern.IsMatch(model.Id);
    }

    internal static string SelectLatestImageModel(IReadOnlyList<SenseNovaModel> models)
    {
        var imageModels = models.Where(IsImageModel).ToList();
        if (imageModels.Count == 0)
        {
            throw new InvalidOperationException(
                "The SenseNova model list does not contain any image generation model.");
        }

        var latestVersion = imageModels.Max(m => ParseImageModelVersion(m.Id));
        var latest = imageModels
            .Where(m => ParseImageModelVersion(m.Id) == latestVersion)
            .ToList();

        return (latest.FirstOrDefault(m => HasTier(m.Id, "lite")) ??
                latest.FirstOrDefault(m => !HasTier(m.Id, "fast")) ??
                latest[0]).Id;
    }

    private static Version ParseImageModelVersion(string id)
    {
        var match = ImageModelVersionPattern.Match(id);
        if (!match.Success)
        {
            return new Version(0, 0, 0);
        }

        var parts = match.Groups["version"].Value
            .Split('.', StringSplitOptions.RemoveEmptyEntries)
            .Select(part => int.TryParse(part, out var value) ? value : 0)
            .Take(3)
            .ToList();
        while (parts.Count < 3)
        {
            parts.Add(0);
        }
        return new Version(parts[0], parts[1], parts[2]);
    }

    private static bool HasTier(string id, string tier) =>
        id.Split('-').Any(part => part.Equals(tier, StringComparison.OrdinalIgnoreCase));

    private static async Task<string> ResolveLatestImageModelAsync(CancellationToken cancellationToken)
    {
        var models = await FetchModelsAsync(GetApiKey(), GetBaseUrl(), cancellationToken);
        return SelectLatestImageModel(models);
    }

    private static async Task<IReadOnlyList<SenseNovaModel>> FetchModelsAsync(
        string apiKey,
        string baseUrl,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/models");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);

        HttpResponseMessage response;
        try
        {
            response = await HttpClient.SendAsync(request, cancellationToken);
        }
        catch (HttpRequestException ex)
        {
            throw new InvalidOperationException($"Failed to reach the SenseNova API: {ex.Message}", ex);
        }

        using (response)
        {
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                throw new InvalidOperationException(
                    $"SenseNova API returned HTTP {(int)response.StatusCode} ({response.ReasonPhrase}) " +
                    $"while listing models: {Truncate(body, 1000)}");
            }

            try
            {
                return ParseModelList(body);
            }
            catch (JsonException ex)
            {
                throw new InvalidOperationException(
                    $"Invalid JSON in the SenseNova model list response: {ex.Message}", ex);
            }
        }
    }

    private static async Task<IReadOnlyList<GeneratedImage>> CallSenseNovaAsync(
        string endpoint,
        JsonObject payload,
        CancellationToken cancellationToken)
    {
        var apiKey = GetApiKey();
        var baseUrl = GetBaseUrl();

        using var request = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}{endpoint}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        request.Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json");

        HttpResponseMessage response;
        try
        {
            response = await HttpClient.SendAsync(request, cancellationToken);
        }
        catch (HttpRequestException ex)
        {
            throw new InvalidOperationException($"Failed to reach the SenseNova API: {ex.Message}", ex);
        }

        using (response)
        {
            var body = await response.Content.ReadAsStringAsync(cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                throw new InvalidOperationException(
                    $"SenseNova API returned HTTP {(int)response.StatusCode} ({response.ReasonPhrase}): {Truncate(body, 1000)}");
            }

            List<ParsedImage> parsed;
            try
            {
                parsed = ParseResponse(body);
            }
            catch (JsonException ex)
            {
                throw new InvalidOperationException($"Invalid JSON in the SenseNova response: {ex.Message}", ex);
            }

            var images = new List<GeneratedImage>(parsed.Count);
            foreach (var item in parsed)
            {
                byte[]? bytes = item.Bytes;
                string? mime = item.MimeType;

                if (bytes is null && !string.IsNullOrEmpty(item.Url))
                {
                    var (downloaded, downloadedMime) = await TryDownloadImageAsync(item.Url, cancellationToken);
                    bytes = downloaded;
                    mime ??= downloadedMime;
                }

                images.Add(new GeneratedImage
                {
                    Url = item.Url,
                    Bytes = bytes,
                    MimeType = DetectImageMime(bytes, mime),
                    RevisedPrompt = item.RevisedPrompt,
                });
            }

            if (images.Count == 0)
            {
                throw new InvalidOperationException(
                    "The SenseNova API response did not contain any image data (b64_json or url). " +
                    "Raw response: " + Truncate(body, 1000));
            }

            return images;
        }
    }

    private sealed record ParsedImage(byte[]? Bytes, string? Url, string? MimeType, string? RevisedPrompt);

    private static List<ParsedImage> ParseResponse(string body)
    {
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        var results = new List<ParsedImage>();

        if (!root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
        {
            return results;
        }

        foreach (var item in data.EnumerateArray())
        {
            var b64 = TryGetString(item, "b64_json");
            var url = TryGetString(item, "url");
            var mime = TryGetString(item, "mime_type");
            var revised = TryGetString(item, "revised_prompt");

            byte[]? bytes = null;
            if (!string.IsNullOrWhiteSpace(b64))
            {
                try
                {
                    bytes = Convert.FromBase64String(b64);
                    if (bytes.Length == 0)
                    {
                        bytes = null;
                    }
                }
                catch (FormatException)
                {
                    bytes = null;
                }
            }

            if (bytes is null && string.IsNullOrWhiteSpace(url))
            {
                continue;
            }

            results.Add(new ParsedImage(bytes, string.IsNullOrWhiteSpace(url) ? null : url, mime, revised));
        }

        return results;
    }

    private static string? TryGetString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static async Task<(byte[]? Bytes, string? Mime)> TryDownloadImageAsync(
        string url,
        CancellationToken cancellationToken)
    {
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromMinutes(2));
            using var response = await HttpClient.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token);
            if (!response.IsSuccessStatusCode)
            {
                return (null, null);
            }
            var bytes = await response.Content.ReadAsByteArrayAsync(timeoutCts.Token);
            return (bytes.Length == 0 ? null : bytes, response.Content.Headers.ContentType?.MediaType);
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            return (null, null);
        }
    }

    private static string DetectImageMime(byte[]? bytes, string? declared)
    {
        if (bytes is { Length: >= 12 })
        {
            if (bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47)
            {
                return "image/png";
            }
            if (bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF)
            {
                return "image/jpeg";
            }
            if (bytes[0] == 0x47 && bytes[1] == 0x49 && bytes[2] == 0x46)
            {
                return "image/gif";
            }
            if (bytes[0] == 0x52 && bytes[1] == 0x49 && bytes[2] == 0x46 && bytes[3] == 0x46 &&
                bytes[8] == 0x57 && bytes[9] == 0x45 && bytes[10] == 0x42 && bytes[11] == 0x50)
            {
                return "image/webp";
            }
        }

        if (!string.IsNullOrWhiteSpace(declared) &&
            declared.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
        {
            return declared;
        }

        return "image/png";
    }

    // ── validation ─────────────────────────────────────────────────────

    private static string RequirePrompt(string? prompt)
    {
        if (string.IsNullOrWhiteSpace(prompt))
        {
            throw new ArgumentException("prompt is required and cannot be empty.");
        }
        return prompt.Trim();
    }

    private static void ValidateCount(int n)
    {
        if (n < 1 || n > MaxImages)
        {
            throw new ArgumentException($"n must be between 1 and {MaxImages}.");
        }
    }

    internal static string NormalizeSize(string? size, bool allowAuto)
    {
        var value = string.IsNullOrWhiteSpace(size)
            ? (allowAuto ? "auto" : "1024x1024")
            : size.Trim();

        if (value.Equals("auto", StringComparison.OrdinalIgnoreCase))
        {
            if (allowAuto)
            {
                return "auto";
            }
            throw new ArgumentException(
                "size must be WIDTHxHEIGHT (e.g. 1024x1024), '2K' or '4K'.");
        }

        if (value.Equals("2K", StringComparison.OrdinalIgnoreCase) ||
            value.Equals("4K", StringComparison.OrdinalIgnoreCase))
        {
            return value.ToUpperInvariant();
        }

        var match = SizePattern.Match(value);
        if (!match.Success ||
            !int.TryParse(match.Groups[1].Value, out var width) ||
            !int.TryParse(match.Groups[2].Value, out var height))
        {
            var allowed = allowAuto ? ", '2K', '4K' or 'auto'" : ", '2K' or '4K'";
            throw new ArgumentException(
                $"Invalid size '{size}'. Expected WIDTHxHEIGHT (e.g. 1024x1024){allowed}.");
        }

        if (width < 512 || width > 4096 || height < 512 || height > 4096)
        {
            throw new ArgumentException(
                $"Invalid size '{size}': width and height must be between 512 and 4096.");
        }
        if (width % 32 != 0 || height % 32 != 0)
        {
            throw new ArgumentException(
                $"Invalid size '{size}': width and height must be multiples of 32.");
        }
        if (width > height * 3 || height > width * 3)
        {
            throw new ArgumentException(
                $"Invalid size '{size}': aspect ratio must be at most 3:1 (or 1:3).");
        }

        return $"{width}x{height}";
    }

    private static List<string> CollectReferenceImages(string? image, string[]? images)
    {
        var refs = new List<string>();
        if (!string.IsNullOrWhiteSpace(image))
        {
            refs.Add(image.Trim());
        }
        if (images is not null)
        {
            foreach (var item in images)
            {
                if (!string.IsNullOrWhiteSpace(item))
                {
                    refs.Add(item.Trim());
                }
            }
        }

        if (refs.Count == 0)
        {
            throw new ArgumentException(
                "edit-image needs at least one input image: pass 'image' or 'images'.");
        }

        foreach (var reference in refs)
        {
            var isHttpUrl = Uri.TryCreate(reference, UriKind.Absolute, out var uri) &&
                (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
            var isDataUri = reference.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase) &&
                reference.Contains(";base64,", StringComparison.OrdinalIgnoreCase);
            if (!isHttpUrl && !isDataUri)
            {
                throw new ArgumentException(
                    "Each input image must be an http(s) URL or a base64 data URI " +
                    "(data:image/png;base64,...); plain base64 strings without a prefix are not supported.");
            }
        }

        return refs;
    }

    // ── local file saving ──────────────────────────────────────────────

    internal static string? ResolveSavePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        var raw = path.Trim();
        var endsWithSeparator = raw.EndsWith('/') || raw.EndsWith('\\');
        var full = Path.IsPathRooted(raw)
            ? Path.GetFullPath(raw)
            : Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory(), raw));

        if (endsWithSeparator && !full.EndsWith(Path.DirectorySeparatorChar) &&
            !full.EndsWith(Path.AltDirectorySeparatorChar))
        {
            full += Path.DirectorySeparatorChar;
        }

        return full;
    }

    private static void SaveImages(IReadOnlyList<GeneratedImage> images, string resolvedPath)
    {
        var endsWithSeparator =
            resolvedPath.EndsWith(Path.DirectorySeparatorChar) ||
            resolvedPath.EndsWith(Path.AltDirectorySeparatorChar);
        var isFolder = endsWithSeparator || Directory.Exists(resolvedPath);

        lock (SaveLock)
        {
            string? folder = null;
            string? fileName = null;

            if (isFolder)
            {
                folder = resolvedPath;
                Directory.CreateDirectory(folder);
            }
            else
            {
                folder = Path.GetDirectoryName(resolvedPath);
                if (!string.IsNullOrEmpty(folder))
                {
                    Directory.CreateDirectory(folder);
                }
                fileName = Path.GetFileName(resolvedPath);
                if (string.IsNullOrEmpty(fileName))
                {
                    throw new ArgumentException($"Invalid save path '{resolvedPath}'.");
                }
            }

            for (var i = 0; i < images.Count; i++)
            {
                var image = images[i];
                if (image.Bytes is null || image.Bytes.Length == 0)
                {
                    continue;
                }

                string candidate;
                if (isFolder)
                {
                    candidate = UniquePath(Path.Combine(
                        folder!,
                        $"image-{i + 1}{ExtensionForMime(image.MimeType)}"));
                }
                else
                {
                    var name = fileName!;
                    if (string.IsNullOrEmpty(Path.GetExtension(name)))
                    {
                        name += ExtensionForMime(image.MimeType);
                    }
                    if (images.Count > 1)
                    {
                        var stem = Path.GetFileNameWithoutExtension(name);
                        var extension = Path.GetExtension(name);
                        name = $"{stem}-{i + 1}{extension}";
                    }
                    candidate = UniquePath(Path.Combine(folder ?? ".", name));
                }

                File.WriteAllBytes(candidate, image.Bytes);
                image.SavedPath = candidate;
            }
        }
    }

    private static string ExtensionForMime(string? mimeType) => mimeType?.ToLowerInvariant() switch
    {
        "image/jpeg" or "image/jpg" => ".jpg",
        "image/webp" => ".webp",
        "image/gif" => ".gif",
        _ => ".png",
    };

    private static string UniquePath(string path)
    {
        if (!File.Exists(path) && !Directory.Exists(path))
        {
            return path;
        }

        var folder = Path.GetDirectoryName(path) ?? ".";
        var stem = Path.GetFileNameWithoutExtension(path);
        var extension = Path.GetExtension(path);

        for (var i = 1; ; i++)
        {
            var candidate = Path.Combine(folder, $"{stem}-{i}{extension}");
            if (!File.Exists(candidate) && !Directory.Exists(candidate))
            {
                return candidate;
            }
        }
    }

    private static string Truncate(string value, int maxLength)
        => value.Length <= maxLength ? value : value[..maxLength] + "…";
}

/// <summary>One image produced by the SenseNova image tools.</summary>
public sealed class GeneratedImage
{
    /// <summary>Temporary image URL valid for 24 hours, when the API returned one.</summary>
    [JsonPropertyName("url")]
    public string? Url { get; init; }

    /// <summary>Decoded image bytes, when the API returned base64 data or the URL could be downloaded.</summary>
    [JsonIgnore]
    public byte[]? Bytes { get; init; }

    /// <summary>Detected or declared MIME type of the image.</summary>
    [JsonPropertyName("mimeType")]
    public string MimeType { get; init; } = "image/png";

    /// <summary>Absolute path the image was saved to, when a save path was given.</summary>
    [JsonPropertyName("path")]
    public string? SavedPath { get; set; }

    /// <summary>Prompt the model actually drew from, when the API returned one.</summary>
    [JsonPropertyName("revisedPrompt")]
    public string? RevisedPrompt { get; init; }
}

/// <summary>Legacy result returned by the SenseNova image API.</summary>
public record ImageResult(
    [property: Description("Temporary image URL(s) valid for 24 hours.")] IReadOnlyList<string> Urls);
