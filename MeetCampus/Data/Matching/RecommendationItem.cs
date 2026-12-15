namespace MeetCampus.Data.Matching;

public sealed class RecommendationItem
{
    public Guid Id { get; set; }
    public Guid RecommendationBatchId { get; set; }
    public RecommendationBatch RecommendationBatch { get; set; } = default!;
    public Guid CandidateUserId { get; set; }
    public int SortOrder { get; set; }
    public decimal CompatibilityScore { get; set; }
    public decimal EvidenceCoverage { get; set; }
    public ICollection<RecommendationExplanationCategory> ExplanationCategories { get; set; } = [];
    public RecommendationDecision Decision { get; set; }
    public DateTimeOffset? DecidedAt { get; set; }
}
