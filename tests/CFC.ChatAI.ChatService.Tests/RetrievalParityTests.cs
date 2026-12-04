using System.Text.Json;
using CFC.ChatAI.ChatService.Contracts;
using CFC.ChatAI.Feedback.Contracts;
using CFC.ChatAI.Pinecone.Contracts;
using CFC.ChatAI.Supabase.Chunks;

namespace CFC.ChatAI.ChatService.Tests;

// Inside this namespace a bare "ChatService" resolves to the CFC.ChatAI.ChatService namespace, so alias the class.
using ChatService = global::CFC.ChatAI.ChatService.Internal.ChatService;

/// <summary>
/// Parity of the live retrieval path (FeedbackService matches -> ChatService.ToCitation -> FormatContext)
/// with Python's app/core/rag.py retrieve_context() and format_context(). These rules previously lived in
/// the unused RagPipeline; they now test the code that serves chat.
/// </summary>
public sealed class RetrievalParityTests
{
    private const int PythonMaxContextLength = 4000;

    // ---- Recorded Python output (tools/make_pipeline_reference.py, feedback reranking off) ----

    public static TheoryData<string> ReferenceQuestions()
    {
        var data = new TheoryData<string>();
        foreach (var reference in LoadReferences())
            data.Add(reference.Question);
        return data;
    }

    [Theory]
    [MemberData(nameof(ReferenceQuestions))]
    public void Live_path_reproduces_python_merged_fields_and_context(string question)
    {
        var reference = LoadReferences().Single(r => r.Question == question);

        // Python's chunks are already merged; feed them back as Supabase rows (no Pinecone metadata)
        // so ToCitation and FormatContext must reproduce Python's fields and context string exactly.
        var citations = reference.Chunks
            .Select(chunk => ChatService.ToCitation(new FeedbackSearchMatch(
                chunk.Rank,
                chunk.Score,
                new PineconeSearchMatch(chunk.ChunkId, (float)chunk.Score, null),
                new Chunk(
                    chunk.ChunkId,
                    chunk.DocId ?? string.Empty,
                    chunk.Text ?? string.Empty,
                    SectionId: chunk.SectionId,
                    SectionTitle: chunk.SectionTitle,
                    Source: chunk.Source,
                    SourceType: chunk.SourceType))))
            .ToArray();

        for (var i = 0; i < citations.Length; i++)
        {
            var expected = reference.Chunks[i];
            var actual = citations[i];
            Assert.Equal(expected.ChunkId, actual.ChunkId);
            Assert.Equal(expected.Text ?? "", actual.Text);
            Assert.Equal(Blank(expected.Source), Blank(actual.Source));
            Assert.Equal(expected.SourceType ?? "document", actual.SourceType);
            Assert.Equal(Blank(expected.DocId), Blank(actual.DocId));
            Assert.Equal(Blank(expected.SectionId), Blank(actual.SectionId));
            Assert.Equal(Blank(expected.SectionTitle), Blank(actual.SectionTitle));
        }

        Assert.Equal(reference.Context, ChatService.FormatContext(citations, PythonMaxContextLength));
    }

    // ---- Merge rules (Python: db_row.get(x) or metadata.get(x)) ----

    [Fact]
    public void Supabase_row_wins_over_pinecone_metadata()
    {
        var citation = ChatService.ToCitation(Match(
            "c1",
            new Chunk("c1", "supabase-doc", "Full text", Source: "from-supabase.docx"),
            Meta(("source", "from-pinecone.docx"), ("doc_id", "pinecone-doc"), ("text", "metadata text"))));

        Assert.Equal("Full text", citation.Text);
        Assert.Equal("from-supabase.docx", citation.Source);
        Assert.Equal("supabase-doc", citation.DocId);
    }

    [Fact]
    public void Missing_row_falls_back_to_pinecone_metadata()
    {
        var citation = ChatService.ToCitation(Match(
            "c1",
            chunk: null,
            Meta(("text", "Metadata text"), ("source", "guide.docx"), ("section_id", "s1"))));

        Assert.Equal("Metadata text", citation.Text);
        Assert.Equal("guide.docx", citation.Source);
        Assert.Equal("s1", citation.SectionId);
        Assert.Equal("document", citation.SourceType); // default when neither side has it
    }

    [Fact]
    public void Empty_content_in_row_falls_back_to_metadata_like_python_or()
    {
        var citation = ChatService.ToCitation(Match(
            "c1",
            new Chunk("c1", "doc", Content: ""),
            Meta(("content", ""), ("text", "Metadata text"))));

        Assert.Equal("Metadata text", citation.Text); // C# ?? would have kept ""
    }

    [Fact]
    public void Empty_string_in_row_falls_back_like_python_or()
    {
        var citation = ChatService.ToCitation(Match(
            "c1",
            new Chunk("c1", "doc", "x", SectionTitle: ""),
            Meta(("section_title", "Intro"))));

        Assert.Equal("Intro", citation.SectionTitle);
    }

    [Fact]
    public void Whitespace_is_a_value_not_missing_like_python_or()
    {
        var citation = ChatService.ToCitation(Match(
            "c1",
            new Chunk("c1", "doc", "x", SectionTitle: " "),
            Meta(("section_title", "Intro"))));

        Assert.Equal(" ", citation.SectionTitle);
    }

    [Fact]
    public void Row_image_paths_are_used_without_vector_metadata()
    {
        string[] paths = ["docs/sample/images/one.png", "docs/sample/images/two.gif"];

        var citation = ChatService.ToCitation(Match("c1", new Chunk("c1", "doc", "x", ImagePaths: paths), null));

        Assert.Equal(paths, citation.ImagePaths);
    }

    [Fact]
    public void Empty_image_list_in_row_falls_back_to_metadata_list()
    {
        using var document = JsonDocument.Parse("""{ "image_paths": ["img/a.png"] }""");
        var metadata = document.RootElement.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.Clone());

        var citation = ChatService.ToCitation(Match("c1", new Chunk("c1", "doc", "x", ImagePaths: []), metadata));

        Assert.Equal(new[] { "img/a.png" }, citation.ImagePaths);
    }

    [Fact]
    public void Start_seconds_zero_is_kept_deliberate_fix_of_python_bug()
    {
        var citation = ChatService.ToCitation(Match(
            "v1",
            new Chunk("v1", "doc", "intro", SourceType: "video", StartSeconds: 0, EndSeconds: 12.5),
            null));

        Assert.Equal(0, citation.StartSeconds); // Python's `or` turned 0 into None
        Assert.Equal(12.5, citation.EndSeconds);
    }

    [Fact]
    public void Score_is_raw_pinecone_similarity_and_adjusted_score_is_kept_separately()
    {
        var match = new FeedbackSearchMatch(1, 0.45, new PineconeSearchMatch("c1", 0.5f, null), null);

        var citation = ChatService.ToCitation(match);

        Assert.Equal(0.5, citation.Score, precision: 6);
        Assert.Equal(0.45, citation.AdjustedScore, precision: 6);
        Assert.Equal(1, citation.Rank);
    }

    // ---- format_context rules ----
    // Each chunk below is 37 characters: "[CHUNK_ID: a]\n" (14) + "Source: guide.docx\n" (19) + "One\n" (4).

    private const string ChunkA = "[CHUNK_ID: a]\nSource: guide.docx\nOne\n";
    private const string ChunkC = "[CHUNK_ID: c]\nSource: guide.docx\nTwo\n";

    [Fact]
    public void Chunk_with_title_includes_title_line()
    {
        var result = ChatService.FormatContext([Citation("abc", "Body text.", title: "Adding Ingredients")], PythonMaxContextLength);

        Assert.Equal("[CHUNK_ID: abc]\nSource: guide.docx\nTitle: Adding Ingredients\nBody text.\n", result);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void Null_or_empty_title_has_no_title_line(string? title)
    {
        Assert.Equal(ChunkA, ChatService.FormatContext([Citation("a", "One", title)], PythonMaxContextLength));
    }

    [Fact]
    public void Multiple_chunks_are_joined_with_separator()
    {
        var result = ChatService.FormatContext([Citation("a", "One"), Citation("c", "Two")], PythonMaxContextLength);

        Assert.Equal(ChunkA + "\n---\n" + ChunkC, result);
    }

    [Fact]
    public void Separator_is_not_counted_toward_max_length()
    {
        // 37 + 37 = 74 fits exactly. If the 5-character separator counted, chunk c would be dropped.
        var result = ChatService.FormatContext([Citation("a", "One"), Citation("c", "Two")], maximumLength: 74);

        Assert.Equal(ChunkA + "\n---\n" + ChunkC, result);
    }

    [Fact]
    public void Stops_at_first_chunk_that_does_not_fit_even_if_a_later_one_would()
    {
        var result = ChatService.FormatContext(
            [Citation("a", "One"), Citation("b", new string('x', 100)), Citation("c", "Two")],
            maximumLength: 74);

        Assert.Equal(ChunkA, result); // Python breaks; it does not skip
    }

    [Fact]
    public void Empty_list_returns_empty_string()
    {
        Assert.Equal("", ChatService.FormatContext([], PythonMaxContextLength));
    }

    // ---- helpers ----

    private static FeedbackSearchMatch Match(
        string id,
        Chunk? chunk,
        IReadOnlyDictionary<string, JsonElement>? metadata) =>
        new(1, 0.9, new PineconeSearchMatch(id, 0.9f, metadata), chunk);

    private static IReadOnlyDictionary<string, JsonElement> Meta(params (string Key, string Value)[] values) =>
        values.ToDictionary(v => v.Key, v => JsonSerializer.SerializeToElement(v.Value));

    private static ChatCitation Citation(string id, string text, string? title = null) =>
        new(1, 0.9, 0.9, id, text, "guide.docx", "document", null, null, null, title, [], null, null, null, null, null, null);

    private static string Blank(string? value) => value ?? string.Empty;

    private static List<PipelineReference> LoadReferences() =>
        JsonSerializer.Deserialize<List<PipelineReference>>(
            File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "TestData", "pipeline_reference.json")),
            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower })!;

    private sealed record ReferenceChunk(
        int Rank,
        double Score,
        string ChunkId,
        string? Text,
        string? Source,
        string? SourceType,
        string? DocId,
        string? SectionId,
        string? SectionTitle);

    private sealed record PipelineReference(string Question, List<ReferenceChunk> Chunks, string Context);
}
