using System.ComponentModel.DataAnnotations;

namespace MeetCampus.Contracts.Features.Profile;

public sealed record UserProfileSetupForm
{
    [Required(ErrorMessage = "ProfileSetup_Required_DisplayName")]
    [StringLength(80, ErrorMessage = "ProfileSetup_Max_DisplayName")]
    public string? DisplayName { get; set; }

    public Guid? GenderId { get; set; }

    public Guid? SexualityId { get; set; }

    [Required(ErrorMessage = "ProfileSetup_Required_StudyDomain")]
    public Guid? StudyDomainId { get; set; }

    [Required(ErrorMessage = "ProfileSetup_Required_School")]
    public Guid? SchoolId { get; set; }

    [Required(ErrorMessage = "ProfileSetup_Required_Language")]
    public Guid? LanguageId { get; set; }

    [MinLength(1, ErrorMessage = "ProfileSetup_Required_Intention")]
    [MaxLength(2, ErrorMessage = "ProfileSetup_Max_Intention")]
    public List<Guid> IntentionIds { get; set; } = [];

    [Required(ErrorMessage = "ProfileSetup_Required_Ethnicity")]
    public Guid? EthnicityId { get; set; }
}
