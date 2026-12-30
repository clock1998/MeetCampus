using System.Net.Mail;
using MeetCampus.Contracts.Features.Administration;
using MeetCampus.Contracts.Features.Auth;
using MeetCampus.Data;
using MeetCampus.Data.Profiles;
using MeetCampus.Data.Questionnaire;
using MeetCampus.Data.User;
using MeetCampus.Features.Account.Services;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace MeetCampus.AdminBootstrap;

public sealed class DevelopmentUserSeeder(
    IHostEnvironment environment,
    IOptions<DevelopmentSeedOptions> options,
    ApplicationDbContext dbContext,
    UserManager<ApplicationUser> userManager,
    ISeedImageUploader imageUploader,
    AccountEligibilityService eligibilityService)
{
    public async Task SeedAsync(CancellationToken cancellationToken = default)
    {
        if (!environment.IsDevelopment())
            throw new InvalidOperationException("Recommendation test users can only be seeded in Development.");
        if (!options.Value.Enabled)
            throw new InvalidOperationException("DevelopmentSeed:Enabled must be explicitly enabled.");

        var password = options.Value.Password;
        if (string.IsNullOrWhiteSpace(password))
            throw new InvalidOperationException("DevelopmentSeed:Password is required.");
        var users = options.Value.Users;
        ValidateUsers(users);
        foreach (var seed in users)
        {
            var candidate = new ApplicationUser { Id = seed.Id, UserName = seed.Email, Email = seed.Email };
            foreach (var validator in userManager.PasswordValidators)
            {
                var result = await validator.ValidateAsync(userManager, candidate, password);
                if (!result.Succeeded)
                    throw new InvalidOperationException($"The development seed password does not meet the Identity password policy: {string.Join(", ", result.Errors.Select(error => error.Description))}");
            }
        }
        var questions = await dbContext.Questions.AsNoTracking()
            .Include(question => question.Category)
            .Include(question => question.Options)
            .OrderBy(question => question.SortOrder).ThenBy(question => question.Id)
            .ToListAsync(cancellationToken);
        ValidateQuestions(questions);

        var studyDomainId = await dbContext.StudyDomains.OrderBy(item => item.Id).Select(item => item.Id).FirstOrDefaultAsync(cancellationToken);
        var schoolId = await dbContext.Schools.OrderBy(item => item.Id).Select(item => item.Id).FirstOrDefaultAsync(cancellationToken);
        var languageId = await dbContext.CampusLanguages.OrderBy(item => item.Id).Select(item => item.Id).FirstOrDefaultAsync(cancellationToken);
        var ethnicityId = await dbContext.UserEthnicities.OrderBy(item => item.Id).Select(item => item.Id).FirstOrDefaultAsync(cancellationToken);
        var intentId = await dbContext.UserIntentions.Where(item => item.Code == "friendship").Select(item => item.Id).SingleOrDefaultAsync(cancellationToken);
        if (studyDomainId == Guid.Empty || schoolId == Guid.Empty || languageId == Guid.Empty || ethnicityId == Guid.Empty || intentId == Guid.Empty)
            throw new InvalidOperationException("Profile lookup data and the friendship intent are required before seeding.");

        var existingUsers = new Dictionary<Guid, ApplicationUser>();
        var legacyUnverifiedUsers = new HashSet<Guid>();
        foreach (var seed in users)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var existingById = await userManager.FindByIdAsync(seed.Id.ToString());
            var existingByEmail = await userManager.FindByEmailAsync(seed.Email);
            if (existingByEmail is not null && existingByEmail.Id != seed.Id
                || existingById is not null && !string.Equals(existingById.Email, seed.Email, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("A configured seed ID or email belongs to a different account.");
            if (existingById is null)
                continue;
            var hasPassword = await userManager.HasPasswordAsync(existingById);
            if (!string.Equals(existingById.UserName, seed.Email, StringComparison.OrdinalIgnoreCase)
                || (hasPassword && !await userManager.CheckPasswordAsync(existingById, password))
                || (await userManager.GetRolesAsync(existingById)).Count != 0
                || (await userManager.GetLoginsAsync(existingById)).Count != 0
                || await userManager.GetTwoFactorEnabledAsync(existingById)
                || await userManager.IsLockedOutAsync(existingById))
                throw new InvalidOperationException("An existing account does not match the development seed account. Refusing to modify it or reset its password.");

            var eligibility = await eligibilityService.GetEligibilityAsync(existingById, cancellationToken);
            var failures = eligibility.Failures & ~AccountEligibilityFailure.ProfileImageMissing;
            if (!hasPassword && seed.Id == Guid.Parse("f1000000-0000-4000-8000-000000000004")
                && string.Equals(seed.Email, "recommendation-unverified@seed.invalid", StringComparison.OrdinalIgnoreCase)
                && seed.Scenario == "OptedOut" && failures == AccountEligibilityFailure.EmailNotVerified)
            {
                legacyUnverifiedUsers.Add(seed.Id);
            }
            else if (failures != ExpectedFailure(seed.Scenario))
            {
                throw new InvalidOperationException($"A development seed account does not match its configured eligibility scenario ({seed.Scenario}). Existing accounts are not reset.");
            }
            existingUsers.Add(seed.Id, existingById);
        }

        foreach (var seed in users)
        {
            cancellationToken.ThrowIfCancellationRequested();
            existingUsers.TryGetValue(seed.Id, out var user);
            if (user is null)
            {
                await using var transaction = await dbContext.Database.BeginTransactionAsync(cancellationToken);
                user = new ApplicationUser
                {
                    Id = seed.Id,
                    UserName = seed.Email,
                    Email = seed.Email,
                    EmailConfirmed = true
                };
                var result = await userManager.CreateAsync(user, password);
                if (!result.Succeeded)
                    throw new InvalidOperationException($"Failed to create a development seed user: {string.Join(", ", result.Errors.Select(error => error.Description))}");

                var profile = new UserProfile
                {
                    Id = Guid.NewGuid(), ApplicationUserId = user.Id, DisplayName = "Member",
                    StudyDomainId = studyDomainId, SchoolId = schoolId, LanguageId = languageId, EthnicityId = ethnicityId
                };
                dbContext.UserProfiles.Add(profile);
                dbContext.UserProfileIntentions.Add(new UserProfileIntention { UserProfileId = profile.Id, UserIntentionId = intentId });
                dbContext.AccountLifecycles.Add(new AccountLifecycle
                {
                    ApplicationUserId = user.Id, Status = AccountStatus.Active,
                    DiscoverabilityOptIn = seed.Scenario != "OptedOut", EmailVerifiedAt = DateTimeOffset.UtcNow
                });
                var answeredQuestions = seed.Scenario == "MissingAnswers" ? questions.SkipLast(1) : questions;
                foreach (var question in answeredQuestions)
                {
                    dbContext.UserAnswers.Add(new UserAnswer
                    {
                        Id = Guid.NewGuid(), ApplicationUserId = user.Id, QuestionId = question.Id,
                        QuestionOptionId = question.Type == QuestionType.Scale ? null : question.Options.OrderBy(option => option.SortOrder).ThenBy(option => option.Id).First().Id,
                        ScaleValue = question.Type == QuestionType.Scale ? question.ScaleMin : null,
                        UpdatedAt = DateTimeOffset.UtcNow
                    });
                }
                await dbContext.SaveChangesAsync(cancellationToken);
                await transaction.CommitAsync(cancellationToken);
            }
            else if (!await userManager.HasPasswordAsync(user))
            {
                await using var transaction = await dbContext.Database.BeginTransactionAsync(cancellationToken);
                if (legacyUnverifiedUsers.Contains(user.Id))
                {
                    user.EmailConfirmed = true;
                    var lifecycle = await dbContext.AccountLifecycles.SingleAsync(item => item.ApplicationUserId == user.Id, cancellationToken);
                    lifecycle.DiscoverabilityOptIn = false;
                    lifecycle.EmailVerifiedAt = DateTimeOffset.UtcNow;
                }
                var result = await userManager.AddPasswordAsync(user, password);
                if (!result.Succeeded)
                    throw new InvalidOperationException($"Failed to set a development seed password: {string.Join(", ", result.Errors.Select(error => error.Description))}");
                await dbContext.SaveChangesAsync(cancellationToken);
                await transaction.CommitAsync(cancellationToken);
            }

            var profileId = await dbContext.UserProfiles.AsNoTracking().Where(profile => profile.ApplicationUserId == user.Id)
                .Select(profile => profile.Id).SingleOrDefaultAsync(cancellationToken);
            if (profileId == Guid.Empty)
                throw new InvalidOperationException("An existing development seed account has no profile; refusing to modify it.");
            if (!await dbContext.UserProfileImages.AsNoTracking().AnyAsync(image => image.UserProfileId == profileId, cancellationToken))
                await imageUploader.UploadAsync(user.Id, cancellationToken);

            var eligibility = await eligibilityService.GetEligibilityAsync(user, cancellationToken);
            if (eligibility.Failures != ExpectedFailure(seed.Scenario))
                throw new InvalidOperationException($"A development seed account does not match its configured eligibility scenario ({seed.Scenario}). Existing accounts are not reset.");
        }
    }

    private static AccountEligibilityFailure ExpectedFailure(string scenario) => scenario switch
    {
        "Eligible" => AccountEligibilityFailure.None,
        "OptedOut" => AccountEligibilityFailure.DiscoverabilityNotOptedIn,
        "MissingAnswers" => AccountEligibilityFailure.AnswersIncomplete,
        _ => throw new InvalidOperationException("Unknown development seed scenario.")
    };

    private static void ValidateUsers(IReadOnlyCollection<DevelopmentSeedUser> users)
    {
        if (users.Count(user => user.Scenario == "Eligible") < 2)
            throw new InvalidOperationException("Configure at least two eligible development seed users.");
        if (users.Any(user => user.Id == Guid.Empty || !MailAddress.TryCreate(user.Email, out var address)
            || !string.Equals(address.Address, user.Email, StringComparison.OrdinalIgnoreCase)
            || !user.Email.EndsWith("@seed.invalid", StringComparison.OrdinalIgnoreCase)
            || user.Scenario is not ("Eligible" or "OptedOut" or "MissingAnswers")))
            throw new InvalidOperationException("Each development seed user needs an ID, a seed.invalid email, and a supported scenario.");
        if (users.Select(user => user.Id).Distinct().Count() != users.Count
            || users.Select(user => user.Email).Distinct(StringComparer.OrdinalIgnoreCase).Count() != users.Count)
            throw new InvalidOperationException("Development seed user IDs and emails must be unique.");
    }

    private static void ValidateQuestions(IReadOnlyCollection<Question> questions)
    {
        if (questions.Count == 0 || !questions.Any(question => question.Category.MatchingWeight > 0))
            throw new InvalidOperationException("At least one question with a positive category weight is required for recommendation scoring.");
        foreach (var question in questions)
        {
            var validAnswerShape = question.Type switch
            {
                QuestionType.SingleChoice => question.Options.Count > 0,
                QuestionType.MultipleChoice => question.Options.Count > 0 && (!question.MaxSelections.HasValue || question.MaxSelections > 0),
                QuestionType.Scale => question.ScaleMin.HasValue && question.ScaleMax.HasValue && question.ScaleMin < question.ScaleMax,
                _ => false
            };
            if (!validAnswerShape || question.ScoringWeight is <= 0 or >= 1 || question.UpdatedAt > DateTimeOffset.UtcNow)
                throw new InvalidOperationException("The questionnaire contains a question that cannot be seeded and scored safely.");
        }
    }
}
