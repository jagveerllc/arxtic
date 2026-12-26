using Arxtic.Domain.Documents;
using FluentAssertions;
using Jagveer.Platform.Contracts.Problems;
using Xunit;

namespace Arxtic.Tests.Documents;

/// <summary>
/// A document's review (CONTRACTS C12.2) as a value: which interval applies, its states over time, and the two
/// reminders an owner gets for each due date.
/// </summary>
public class DocumentReviewTests
{
    private static readonly DateTime Start = new(2026, 3, 1, 9, 0, 0, DateTimeKind.Utc);
    private static readonly Guid Owner = Guid.NewGuid();
    private static readonly Guid Editor = Guid.NewGuid();

    [Fact]
    public void TheInterval_IsTheDocumentsOwn_ElseItsProjects_ElseTheBuiltInOne()
    {
        DocumentReview.EffectiveInterval(14, 30).Should().Be((14, ReviewIntervalSource.Document));
        DocumentReview.EffectiveInterval(null, 30).Should().Be((30, ReviewIntervalSource.Project));
        DocumentReview.EffectiveInterval(null, null).Should().Be((DocumentReview.DefaultIntervalDays, ReviewIntervalSource.Default));
    }

    [Fact]
    public void ADocumentWithoutOwnerOrVerification_IsntReviewed()
    {
        var review = new DocumentReview(Guid.NewGuid(), Guid.NewGuid(), Start);
        review.Assign(null, 30, Start);

        review.IsReviewed.Should().BeFalse();
        review.StatusAt(Start.AddDays(400), 30).Should().BeNull();
        review.ReminderDue(Start.AddDays(400), 30).Should().BeNull();
    }

    [Fact]
    public void AVerifiedDocument_IsDueAnIntervalLater_AndOverdueAWeekAfterThat()
    {
        var review = new DocumentReview(Guid.NewGuid(), Guid.NewGuid(), Start);
        var verification = review.Verify(Editor, "  Checked the prices  ", Start);

        verification.Note.Should().Be("Checked the prices");
        verification.UserId.Should().Be(Editor);
        review.VerifiedByUserId.Should().Be(Editor);
        var due = Start.AddDays(30);
        review.StatusAt(due.AddTicks(-1), 30).Should().Be(new ReviewStatus(ReviewState.Verified, due));
        review.StatusAt(due, 30).Should().Be(new ReviewStatus(ReviewState.Due, due));
        review.StatusAt(due + DocumentReview.OverdueAfter - TimeSpan.FromTicks(1), 30)!.State.Should().Be(ReviewState.Due);
        review.StatusAt(due + DocumentReview.OverdueAfter, 30)!.State.Should().Be(ReviewState.Overdue);
        // A longer interval moves the due date with it.
        review.StatusAt(due, 90)!.State.Should().Be(ReviewState.Verified);
    }

    [Fact]
    public void ANewOwner_OfADocumentNeverVerified_HasItsReviewDueAtOnce()
    {
        var review = new DocumentReview(Guid.NewGuid(), Guid.NewGuid(), Start);
        review.Assign(Owner, null, Start);

        review.StatusAt(Start, 90).Should().Be(new ReviewStatus(ReviewState.Due, Start));
        review.ReminderDue(Start, 90).Should().Be((ReviewReminder.Due, Start));
    }

    [Fact]
    public void TheOwner_IsRemindedOnceWhenDue_AndOnceMoreWhenOverdue()
    {
        var review = new DocumentReview(Guid.NewGuid(), Guid.NewGuid(), Start);
        review.Assign(Owner, 30, Start);
        review.Verify(Editor, null, Start);
        var due = Start.AddDays(30);

        review.ReminderDue(due.AddMinutes(-1), 30).Should().BeNull("it isn't due yet");
        review.ReminderDue(due, 30).Should().Be((ReviewReminder.Due, due));

        Reminded(review, due, ReviewReminder.Due);
        review.ReminderDue(due.AddDays(3), 30).Should().BeNull("the due reminder went out");
        review.ReminderDue(due.AddDays(7), 30).Should().Be((ReviewReminder.Overdue, due));

        Reminded(review, due, ReviewReminder.Overdue);
        review.ReminderDue(due.AddDays(60), 30).Should().BeNull("both went out");
    }

    [Fact]
    public void AReviewFoundOverdue_GetsOnlyTheOverdueReminder()
    {
        var review = new DocumentReview(Guid.NewGuid(), Guid.NewGuid(), Start);
        review.Assign(Owner, 30, Start);
        review.Verify(Editor, null, Start);
        var due = Start.AddDays(30);

        review.ReminderDue(due.AddDays(10), 30).Should().Be((ReviewReminder.Overdue, due));
        Reminded(review, due, ReviewReminder.Overdue);
        review.ReminderDue(due.AddDays(11), 30).Should().BeNull("an overdue reminder covers the due one");
    }

    [Fact]
    public void Verifying_StartsANewDueDate_AndForgetsTheReminders()
    {
        var review = new DocumentReview(Guid.NewGuid(), Guid.NewGuid(), Start);
        review.Assign(Owner, 30, Start);
        review.Verify(Editor, null, Start);
        Reminded(review, Start.AddDays(30), ReviewReminder.Overdue);

        var later = Start.AddDays(40);
        review.Verify(Owner, null, later);

        review.RemindedDueAt.Should().BeNull();
        review.RemindedStage.Should().BeNull();
        review.StatusAt(later, 30).Should().Be(new ReviewStatus(ReviewState.Verified, later.AddDays(30)));
        review.ReminderDue(later.AddDays(30), 30).Should().Be((ReviewReminder.Due, later.AddDays(30)));
    }

    [Fact]
    public void ChangingTheOwner_StartsAfresh_KeepingTheOwnerUnchangedDoesnt()
    {
        var review = new DocumentReview(Guid.NewGuid(), Guid.NewGuid(), Start);
        review.Assign(Owner, null, Start);
        Reminded(review, Start, ReviewReminder.Due);

        review.Assign(Owner, 14, Start.AddDays(1));
        review.OwnerSince.Should().Be(Start, "the same owner keeps their start");
        review.RemindedDueAt.Should().Be(Start);

        var other = Guid.NewGuid();
        review.Assign(other, 14, Start.AddDays(2));
        review.OwnerSince.Should().Be(Start.AddDays(2));
        review.RemindedDueAt.Should().BeNull("a new owner is reminded even about a due date the previous one was");

        review.Assign(null, 14, Start.AddDays(3));
        review.OwnerUserId.Should().BeNull();
        review.OwnerSince.Should().BeNull();
        review.IsReviewed.Should().BeFalse();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(731)]
    public void AnIntervalOutsideOneDayToTwoYears_IsRefused(int days)
    {
        var review = new DocumentReview(Guid.NewGuid(), Guid.NewGuid(), Start);

        FluentActions.Invoking(() => review.Assign(Owner, days, Start)).Should().Throw<RuleException>();
        FluentActions.Invoking(() => new ProjectReviewSettings(Guid.NewGuid(), Guid.NewGuid(), Start).Set(days, false, Start))
            .Should().Throw<RuleException>();
    }

    [Fact]
    public void ANote_IsTrimmed_EmptyIsNone_AndAtMost500Characters()
    {
        var review = new DocumentReview(Guid.NewGuid(), Guid.NewGuid(), Start);

        review.Verify(Editor, "   ", Start).Note.Should().BeNull();
        review.Verify(Editor, new string('a', 500), Start).Note.Should().HaveLength(500);
        FluentActions.Invoking(() => review.Verify(Editor, new string('a', 501), Start)).Should().Throw<RuleException>();
    }

    private static void Reminded(DocumentReview review, DateTime dueAt, ReviewReminder reminder)
    {
        typeof(DocumentReview).GetProperty(nameof(DocumentReview.RemindedDueAt))!.SetValue(review, dueAt);
        typeof(DocumentReview).GetProperty(nameof(DocumentReview.RemindedStage))!.SetValue(review, reminder);
    }
}
