# Discogs Adder

A small test application for [discogs-mcp](https://github.com/michielryvers/discogs-mcp). It provides a chat-like interface where an AI agent searches Discogs by catalog number or barcode, narrows down to the exact release through multi-choice questions, and adds it to your collection.

## Prerequisites

- [.NET 10 SDK](https://dotnet.microsoft.com/download)
- An OpenAI API key
- A Discogs personal access token (get one at [discogs.com/settings/developers](https://www.discogs.com/settings/developers))

## Running

```
dotnet run
```

Then open [http://localhost:5172](http://localhost:5172). On first visit you'll be prompted to enter your model name, OpenAI API key, and Discogs token. These are stored in your browser's localStorage and sent per-request.

## Models

The default model is `gpt-5-mini`. `gpt-5-nano` works as well but tends to be a bit less user-friendly in its responses.

## How it works

1. You enter a catalog number or barcode
2. The agent searches Discogs via the MCP server
3. If multiple matches exist, it asks disambiguating questions (format, country, year, etc.)
4. Once the exact release is identified, it shows a release card with cover art
5. You confirm, and it adds the release to your Discogs collection
