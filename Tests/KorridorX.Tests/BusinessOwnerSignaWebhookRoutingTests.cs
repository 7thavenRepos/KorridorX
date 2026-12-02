using System.Text;
using System.Text.Json;
using KorridorX.Services.Compliance;
using KorridorX.Services.Webhooks;
using Xunit;

namespace KorridorX.Tests;

public sealed class BusinessOwnerSignaWebhookRoutingTests
{
    private const string Merchant = "4ca310fc-074a-4306-b29e-0d34ea5dfcce";
    private const string Session = "55b6469b-f268-4b0a-98ba-dfe24170961f";
    private const string OwnerReference = "kx-owner-11111111111111111111111111111111-22222222222222222222222222222222";
    private const string PersonReference = "kx-person-33333333333333333333333333333333";
    private static readonly Guid OwnerAttempt = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly Guid IndividualAttempt = Guid.Parse("33333333-3333-3333-3333-333333333333");

    [Fact]
    public void OwnerNotificationBeforeOperatorBindingRemainsUnknown()
    {
        var route = SignaWebhookService.ResolveRecipient(Notification(OwnerReference), []);

        Assert.Equal(SignaWebhookRecipientKind.Unknown, route.Kind);
        Assert.Null(route.AttemptId);
    }

    [Fact]
    public void BoundOwnerSessionRoutesOnlyToOwnerReconciliation()
    {
        var route = SignaWebhookService.ResolveRecipient(Notification(OwnerReference), [Owner()]);

        Assert.Equal(SignaWebhookRecipientKind.BusinessOwner, route.Kind);
        Assert.Equal(OwnerAttempt, route.AttemptId);
        Assert.NotEqual(IndividualAttempt, route.AttemptId);
    }

    [Fact]
    public void ExistingIndividualSessionRetainsItsSeparateRecipient()
    {
        var route = SignaWebhookService.ResolveRecipient(Notification(PersonReference), [Individual()]);

        Assert.Equal(SignaWebhookRecipientKind.Individual, route.Kind);
        Assert.Equal(IndividualAttempt, route.AttemptId);
    }

    [Fact]
    public void SameUuidInBothTablesIsAmbiguousEvenWhenOnlyOwnerReferenceMatches()
    {
        var route = SignaWebhookService.ResolveRecipient(Notification(OwnerReference), [Individual(), Owner()]);

        Assert.Equal(SignaWebhookRecipientKind.Ambiguous, route.Kind);
        Assert.Null(route.AttemptId);
    }

    [Fact]
    public void SameUuidInBothTablesIsAmbiguousEvenWhenOnlyIndividualReferenceMatches()
    {
        var route = SignaWebhookService.ResolveRecipient(Notification(PersonReference), [Individual(), Owner()]);

        Assert.Equal(SignaWebhookRecipientKind.Ambiguous, route.Kind);
        Assert.Null(route.AttemptId);
    }

    [Fact]
    public void SoftDeletedHistoricalBindingCannotReleaseSessionForAnotherSubject()
    {
        var oldIndividual = Individual() with { IsCurrent = false, IsDeleted = true };
        var route = SignaWebhookService.ResolveRecipient(Notification(OwnerReference), [oldIndividual, Owner()]);

        Assert.Equal(SignaWebhookRecipientKind.Ambiguous, route.Kind);
        Assert.Null(route.AttemptId);
    }

    [Fact]
    public void DuplicateBindingsWithinOneSubjectTypeAreAlsoAmbiguous()
    {
        var secondOwner = Owner() with { AttemptId = Guid.NewGuid() };
        var route = SignaWebhookService.ResolveRecipient(Notification(OwnerReference), [Owner(), secondOwner]);

        Assert.Equal(SignaWebhookRecipientKind.Ambiguous, route.Kind);
        Assert.Null(route.AttemptId);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public void SupersededOrDeletedSingleOwnerBindingIsStale(bool current, bool deleted)
    {
        var candidate = Owner() with { IsCurrent = current, IsDeleted = deleted };
        var route = SignaWebhookService.ResolveRecipient(Notification(OwnerReference), [candidate]);

        Assert.Equal(SignaWebhookRecipientKind.Stale, route.Kind);
        Assert.Equal(OwnerAttempt, route.AttemptId);
    }

    [Theory]
    [InlineData("wrong-reference")]
    [InlineData(PersonReference)]
    [InlineData(" KX-OWNER")]
    public void ReferenceMismatchNeverRoutesToMatchingSession(string suppliedReference)
    {
        var route = SignaWebhookService.ResolveRecipient(Notification(suppliedReference), [Owner()]);

        Assert.Equal(SignaWebhookRecipientKind.CorrelationMismatch, route.Kind);
        Assert.Null(route.AttemptId);
    }

    [Fact]
    public void MerchantMismatchNeverRoutesEvenWithMatchingReference()
    {
        var wrongMerchant = Owner() with { ProviderBusinessId = "9b9f2a0f-f6f2-4215-8a97-df3787b2f769" };
        var route = SignaWebhookService.ResolveRecipient(Notification(OwnerReference), [wrongMerchant]);

        Assert.Equal(SignaWebhookRecipientKind.CorrelationMismatch, route.Kind);
        Assert.Null(route.AttemptId);
    }

    [Fact]
    public void AuthenticatedBodyVerdictCannotChangeRecipientOrApproveAnything()
    {
        var approved = ParsedNotification("APPROVED");
        var rejected = ParsedNotification("REJECTED");

        Assert.Equal(approved, rejected);
        Assert.Equal(SignaWebhookService.ResolveRecipient(approved, [Owner()]),
            SignaWebhookService.ResolveRecipient(rejected, [Owner()]));
        Assert.Null(typeof(SignaWebhookRecipient).GetProperty("IsApproved"));
        Assert.DoesNotContain(OwnerReference, Owner().ToString());
    }

    [Fact]
    public void IndividualAndOwnerBindingWritersShareOneCanonicalSessionLockKey()
    {
        var fingerprint = new string('a', 64);
        var key = SignaSessionBindingLease.CreateLockKey(fingerprint, Session);

        Assert.Equal(key, SignaSessionBindingLease.CreateLockKey(fingerprint.ToUpperInvariant(), Session.ToUpperInvariant()));
        Assert.NotEqual(key, SignaSessionBindingLease.CreateLockKey(new string('b', 64), Session));
        Assert.NotEqual(key, SignaSessionBindingLease.CreateLockKey(fingerprint, "f9d58efa-866e-4cdb-83b7-fec59d7eb5b8"));
        Assert.DoesNotContain(Session, key);
        Assert.DoesNotContain(OwnerReference, key);
        Assert.StartsWith("korridorx:signa-session-binding:", key);
    }

    [Theory]
    [InlineData("")]
    [InlineData("arbitrary-session")]
    [InlineData("00000000-0000-0000-0000-000000000000")]
    [InlineData(" 55b6469b-f268-4b0a-98ba-dfe24170961f ")]
    public void InvalidSessionCannotProduceAWeakerBindingLock(string session)
    {
        Assert.Throws<ArgumentException>(() => SignaSessionBindingLease.CreateLockKey(new string('a', 64), session));
    }

    [Theory]
    [InlineData("")]
    [InlineData("short")]
    [InlineData("zzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzz")]
    public void InvalidConnectionCannotProduceAWeakerBindingLock(string fingerprint)
    {
        Assert.Throws<ArgumentException>(() => SignaSessionBindingLease.CreateLockKey(fingerprint, Session));
    }

    private static SignaWebhookNotification Notification(string reference) =>
        new("merchant.kyc.session.completed", Session, Merchant, reference);

    private static SignaWebhookBindingCandidate Owner() =>
        new(OwnerAttempt, SignaWebhookRecipientKind.BusinessOwner, Merchant, OwnerReference, true, false);

    private static SignaWebhookBindingCandidate Individual() =>
        new(IndividualAttempt, SignaWebhookRecipientKind.Individual, Merchant, PersonReference, true, false);

    private static SignaWebhookNotification ParsedNotification(string verdict) =>
        SignaWebhookService.ParseNotification(JsonSerializer.SerializeToUtf8Bytes(new
        {
            @event = "merchant.kyc.session.completed",
            data = new { session_id = Session, business_id = Merchant, customer_reference = OwnerReference, result = verdict }
        }));
}
