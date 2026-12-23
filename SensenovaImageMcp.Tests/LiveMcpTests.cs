using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using SensenovaImageMcp.Tools;
using Xunit;

namespace SensenovaImageMcp.Tests;

public sealed class LiveFactAttribute : FactAttribute
{
    public LiveFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(LiveMcpTests.TokenEnvVar)))
        {
            Skip = $"{LiveMcpTests.TokenEnvVar} is not set; skipping live MCP test.";
        }
    }
}

[Trait("Category", "Live")]
public class LiveMcpTests
{
    internal const string TokenEnvVar = "SENSENOVA_TOKENPLAN_KEY";

    private const string TestPrompt = """
        Dark fantasy creature concept art, full-body portrait of a mythical three-headed cat-serpent chimera, centered composition, dramatic rim lighting, highly detailed painterly illustration, no text.

        HEADS: Three distinct cat heads on one feline upper torso, all facing forward, clearly separated and each with its own distinct fur: LEFT head is a Chinese Li Hua tabby cat (狸花猫) with brown-grey mackerel stripes, dark tabby markings on forehead and green eyes; CENTER head is a plump orange ginger tabby cat (橘猫) with warm orange fur and darker orange stripes and amber eyes; RIGHT head is a pure white cat (白猫) with silky snow-white fur, long white whiskers and pale blue eyes. All three heads have pointed cat ears, feline muzzles, sharp teeth slightly bared, and expressive glowing eyes.

        HORN: A single prominent spiraled golden-ivory unicorn horn rises from the forehead of the central orange cat head, glowing softly.

        WINGS: A pair of huge demon bat wings spread wide behind the shoulders, dark charcoal-black leathery membrane with jagged torn edges, visible bony ribs and crimson veins, menacing demonic silhouette.

        LOWER BODY: Below the feline chest the body transforms into a long thick coiled serpent tail, covered entirely in overlapping shimmering fish scales (distinct individual fish-scale pattern, iridescent bronze-teal and dark emerald with metallic highlights), curling into an S-shaped coil with a tapered scaled tail tip.

        CLAWS: Exactly seven visible feline paws with sharp curved claws emerging along the sides of the scaled serpent body — clearly countable, seven clawed limbs total, each with defined toes and extended talons.

        Atmosphere: moody dark violet-black smoky background, arcane embers and faint magical glow, cinematic lighting that highlights the tabby stripes, orange fur, white fur, fish scales, horn and demon wings. Sharp focus, intricate detail, symmetrical balanced hero framing.
        """;

    [LiveFact]
    public async Task StdioMcp_GenerateImage_WithRealApiKey()
    {
        var apiKey = Environment.GetEnvironmentVariable(TokenEnvVar);
        Assert.False(string.IsNullOrWhiteSpace(apiKey), $"{TokenEnvVar} is not set.");
        var key = apiKey!.Trim();

        var serverDll = Path.Combine(AppContext.BaseDirectory, "SensenovaImageMcp.dll");
        Assert.True(File.Exists(serverDll), $"MCP server assembly not found at {serverDll}");

        var stderr = new List<string>();
        var environment = StdioClientTransportOptions.GetDefaultEnvironmentVariables();
        environment["SENSENOVA_IMAGE_MCP_KEY"] = key;
        environment["SENSENOVA_IMAGE_MCP_WAIT_SECONDS"] = "60";
        Directory.CreateDirectory(TestPaths.TempDirectory);
        var outputPath = Path.Combine(TestPaths.TempDirectory, "chimera.png");

        var transport = new StdioClientTransport(new StdioClientTransportOptions
        {
            Command = "dotnet",
            Arguments = [serverDll],
            WorkingDirectory = TestPaths.TempDirectory,
            InheritEnvironmentVariables = false,
            EnvironmentVariables = environment,
            StandardErrorLines = line =>
            {
                lock (stderr)
                {
                    stderr.Add(line);
                }
            },
            ShutdownTimeout = TimeSpan.FromSeconds(10),
        });

        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(10));
        await using var client = await McpClient.CreateAsync(transport, cancellationToken: timeout.Token);

        var tools = await client.ListToolsAsync(cancellationToken: timeout.Token);
        Assert.Contains(tools, tool => tool.Name == "generate-image");
        Assert.Contains(tools, tool => tool.Name == "edit-image");
        Assert.Contains(tools, tool => tool.Name == "generation-result");

        var result = await client.CallToolAsync(
            "generate-image",
            new Dictionary<string, object?>
            {
                ["prompt"] = TestPrompt,
                ["size"] = "1024x1024",
                ["path"] = outputPath,
            },
            cancellationToken: timeout.Token);
        Assert.False(result.IsError, TextOf(result));

        var structured = Structured(result);
        var jobId = structured.GetProperty("jobId").GetString();
        Assert.False(string.IsNullOrWhiteSpace(jobId));

        while (structured.GetProperty("status").GetString() == "pending")
        {
            result = await client.CallToolAsync(
                "generation-result",
                new Dictionary<string, object?> { ["id"] = jobId },
                cancellationToken: timeout.Token);
            Assert.False(result.IsError, TextOf(result));
            structured = Structured(result);
        }

        Assert.Equal("completed", structured.GetProperty("status").GetString());

        var model = structured.GetProperty("model").GetString();
        Assert.False(string.IsNullOrWhiteSpace(model));
        var expectedModel = await GetLatestImageModelAsync(key, timeout.Token);
        Assert.Equal(expectedModel, model, ignoreCase: true);

        var images = structured.GetProperty("images");
        Assert.True(images.GetArrayLength() > 0);
        var savedPath = images[0].GetProperty("path").GetString();
        Assert.False(string.IsNullOrWhiteSpace(savedPath));
        Assert.StartsWith(TestPaths.TempDirectory, savedPath, StringComparison.OrdinalIgnoreCase);
        Assert.True(File.Exists(savedPath), $"Expected generated image at {savedPath}");
        Assert.True(new FileInfo(savedPath!).Length > 0);

        var imageBlocks = result.Content.OfType<ImageContentBlock>().ToList();
        Assert.NotEmpty(imageBlocks);
        Assert.All(imageBlocks, block => Assert.True(block.DecodedData.Length > 0));
    }

    private static async Task<string> GetLatestImageModelAsync(string apiKey, CancellationToken cancellationToken)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://token.sensenova.cn/v1/models");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        using var response = await http.SendAsync(request, cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        Assert.True(
            response.IsSuccessStatusCode,
            $"GET /v1/models failed with HTTP {(int)response.StatusCode}: {body}");

        var models = ImageTools.ParseModelList(body);
        return ImageTools.SelectLatestImageModel(models);
    }

    private static JsonElement Structured(CallToolResult result)
    {
        Assert.NotNull(result.StructuredContent);
        return result.StructuredContent!.Value;
    }

    private static string TextOf(CallToolResult result) =>
        string.Join("\n", result.Content.OfType<TextContentBlock>().Select(text => text.Text));
}
