namespace CFC.ChatAI.ChatService.Contracts;

/// <summary>A feedback-reranked retrieved chunk and the source metadata used by the chat response.</summary>
/// <param name="Rank">1-based position after feedback reranking.</param>
/// <param name="Score">Raw Pinecone similarity, like Python's <c>score</c>. Used for image relevance.</param>
/// <param name="AdjustedScore">Feedback-adjusted score that determined <paramref name="Rank"/>, like Python's <c>adjusted_score</c>.</param>
public sealed record ChatCitation(
    int Rank,
    double Score,
    double AdjustedScore,
    string ChunkId,
    string Text,
    string? Source,
    string SourceType,
    string? DocId,
    string? SectionId,
    string? SectionPath,
    string? SectionTitle,
    IReadOnlyList<string> ImagePaths,
    double? StartSeconds,
    double? EndSeconds,
    string? VideoUrl,
    string? TxtUrl,
    string? SrtUrl,
    string? VttUrl);
