# SenseNova Image MCP

[![NuGet](https://img.shields.io/nuget/v/SensenovaImageMcp.svg)](https://www.nupkg.org/packages/SensenovaImageMcp)
[![NuGet Downloads](https://img.shields.io/nuget/dt/SensenovaImageMcp.svg)](https://www.nupkg.org/packages/SensenovaImageMcp)
[![CI](https://github.com/zhangchaoza/sensenova-image-mcp/actions/workflows/ci.yml/badge.svg)](https://github.com/zhangchaoza/sensenova-image-mcp/actions/workflows/ci.yml)
[![CD](https://github.com/zhangchaoza/sensenova-image-mcp/actions/workflows/cd.yml/badge.svg)](https://github.com/zhangchaoza/sensenova-image-mcp/actions/workflows/cd.yml)
[![GitHub Release](https://img.shields.io/github/v/release/zhangchaoza/sensenova-image-mcp)](https://github.com/zhangchaoza/sensenova-image-mcp/releases)
[![License](https://img.shields.io/github/license/zhangchaoza/sensenova-image-mcp)](https://github.com/zhangchaoza/sensenova-image-mcp/blob/main/LICENSE)
[![.NET](https://img.shields.io/badge/.NET-10.0-512BD4)](https://dotnet.microsoft.com/download)

An MCP server (C#/.NET) that exposes SenseTime **SenseNova** image models through tools:

- `generate-image` — text-to-image generation.
- `edit-image` — edit or combine one or more existing images (URL or base64 data URI) from a text instruction.
- `generation-result` — wait for and retrieve an image that `generate-image` or `edit-image` reported as still running.

Neither image tool takes a `model` parameter. Before each image call the server reads
`GET /v1/models` and automatically picks the latest image generation model, preferring a `lite`
variant when available. Results are returned inline as MCP image content (up to 5 MB per image),
optionally saved to a file or folder of your choice, and include the temporary image URL when the
API returns one (URLs are valid for 24 hours).

If the API does not finish within about 20 seconds, the call returns a job id instead of blocking.
Call `generation-result` with that id (repeatedly, if needed) to get the finished image; the job
keeps running in the background for up to 15 minutes and finished jobs are kept for 1 hour.

## Requirements

- [.NET SDK 10](https://dotnet.microsoft.com/download) (the project targets `net10.0`).
- A [SenseNova API key](https://platform.sensenova.cn/) provided via the
  `SENSENOVA_IMAGE_MCP_KEY` environment variable.

Optional environment variables:

- `SENSENOVA_IMAGE_MCP_BASE_URL` — override the API base URL (defaults to `https://token.sensenova.cn/v1`).
- `SENSENOVA_IMAGE_MCP_WAIT_SECONDS` — how long a call waits before returning a job id (defaults to 20, from 0 to 600).

## Example configuration

```json
{
  "servers": {
    "sensenova-image-mcp": {
      "type": "stdio",
      "command": "dotnet",
      "args": ["run", "--project", "<PATH TO PROJECT DIRECTORY>"],
      "env": {
        "SENSENOVA_IMAGE_MCP_KEY": "<your api key>"
      }
    }
  }
}
```

## Tools

### generate-image

Generates images from a text description.

| Parameter      | Type   | Default     | Notes |
|----------------|--------|-------------|-------|
| `prompt`       | string | (required)  | Detailed text description of the image. |
| `size`         | string | `1024x1024` | `WIDTHxHEIGHT` (e.g. `1024x1024`, `2752x1536`), `2K` or `4K`. Width and height are multiples of 32 between 512 and 4096, max ratio 3:1. |
| `n`            | int    | `1`         | Number of images to generate, from 1 to 4. |
| `watermark`    | bool   | `false`     | Whether to add a watermark. |
| `promptExtend` | bool   | `true`      | Whether to auto-extend/optimize the prompt. |
| `path`         | string | (none)      | Optional file (e.g. `assets/hero.png`) or folder to save the image(s) to, relative or absolute. With `n > 1` a number is added to the file name. Existing files are never overwritten. |

### edit-image

Edits or combines one or more existing images from a text instruction.

| Parameter      | Type     | Default     | Notes |
|----------------|----------|-------------|-------|
| `prompt`       | string   | (required)  | Instruction describing how to change the image(s). |
| `image`        | string   | (none)      | A single input image: an `https`/`http` URL or a base64 data URI (`data:image/png;base64,...`). |
| `images`       | string[] | (none)      | One or more input images (URLs or data URIs) to edit, combine or draw from. Pass either `image`, `images`, or both; at least one is required. |
| `size`         | string   | `auto`      | `WIDTHxHEIGHT`, `2K`, `4K` or `auto` (keep the model's default). Same limits as `generate-image`. |
| `n`            | int      | `1`         | Number of images to produce, from 1 to 4. |
| `watermark`    | bool     | `false`     | Whether to add a watermark. |
| `promptExtend` | bool     | `true`      | Whether to auto-extend/optimize the prompt. |
| `path`         | string   | (none)      | Optional file or folder to save the image(s) to. Existing files are never overwritten. |

### generation-result

Waits for an image that `generate-image` or `edit-image` said is still being made.

| Parameter | Type   | Default    | Notes |
|-----------|--------|------------|-------|
| `id`      | string | (required) | The job id returned by `generate-image` or `edit-image`. |

It answers within about 20 seconds; if the job is still running, call it again with the same id
(do not generate the image again). Jobs run for up to 15 minutes and finished jobs are kept for
1 hour.

## Testing the MCP Server

Once configured, you can ask your MCP client to generate or edit an image, for example
`Generate an image of a red apple on a white background` or
`Change the background of the image to a mountain scene`. The client should prompt you to use
the `generate-image` / `edit-image` tool on the `sensenova-image-mcp` MCP server.

## Publishing to NuGet.org

1. Run `dotnet pack -c Release` to create the NuGet package
2. Publish to NuGet.org with `dotnet nuget push bin/Release/*.nupkg --api-key <your-api-key> --source https://api.nuget.org/v3/index.json`

## Using the MCP Server from NuGet.org

Once the MCP server package is published to NuGet.org, you can configure it in your preferred IDE. Both VS Code and Visual Studio use the `dnx` command to download and install the MCP server package from NuGet.org.

- **VS Code**: Create a `<WORKSPACE DIRECTORY>/.vscode/mcp.json` file
- **Visual Studio**: Create a `<SOLUTION DIRECTORY>\.mcp.json` file

For both VS Code and Visual Studio, the configuration file uses the following server definition:

```json
{
  "servers": {
    "sensenova-image-mcp": {
      "type": "stdio",
      "command": "dnx",
      "args": [
        "<your package ID here>",
        "--version",
        "<your package version here>",
        "--yes"
      ]
    }
  }
}
```

## Running Tests

The project includes xUnit tests that verify the image generation and editing logic against a mock
transport, plus a live MCP test that talks to the server over stdio using the
`SENSENOVA_TOKENPLAN_KEY` environment variable (skipped when that variable is not set):
Test images are written under `temp/` in the repository root and are left there after the tests finish.

```bash
# Run all tests
dotnet test sensenova-image-mcp.slnx

# Run specific test class
dotnet test --filter "FullyQualifiedName~ImageToolsTests"

# Run only the live MCP stdio test (requires SENSENOVA_TOKENPLAN_KEY)
dotnet test sensenova-image-mcp.slnx --filter "Category=Live"
```

## More information

.NET MCP servers use the [ModelContextProtocol](https://www.nuget.org/packages/ModelContextProtocol) C# SDK. For more information about MCP:

- [Official Documentation](https://modelcontextprotocol.io/)
- [Protocol Specification](https://spec.modelcontextprotocol.io/)
- [GitHub Organization](https://github.com/modelcontextprotocol)
- [MCP C# SDK](https://csharp.sdk.modelcontextprotocol.io/)
