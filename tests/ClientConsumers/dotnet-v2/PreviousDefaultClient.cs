using Crm.Client;
using Corvus.Text.Json.OpenApi;
using Models = Crm.Client.Models;

// A consumer implementation of the interface shipped before Wave 2.5 (ff6956d).
// Compilation catches new obligations on existing default-client implementations.
internal sealed class PreviousDefaultClient : IApiDefaultClient
{
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    public ValueTask<ListMyTenantsResponse> ListMyTenantsAsync(
        Models.Schema.Source limit,
        Models.Schema1.Source cursor,
        CancellationToken cancellationToken,
        ValidationMode validationMode,
        ValidationMode responseValidationMode)
        => throw new NotSupportedException();

    public ValueTask<CreateTenantResponse> CreateTenantAsync(
        Models.CreateTenant.Source body,
        CancellationToken cancellationToken,
        ValidationMode validationMode,
        ValidationMode responseValidationMode)
        => throw new NotSupportedException();

    public ValueTask<CreateTenantResponse> CreateTenantAsync<TContext>(
        Models.CreateTenant.Source<TContext> body,
        CancellationToken cancellationToken,
        ValidationMode validationMode,
        ValidationMode responseValidationMode)
        where TContext : allows ref struct
        => throw new NotSupportedException();

    public ValueTask<ListMembershipsResponse> ListMembershipsAsync(
        Models.JsonUuid.Source xTenantId,
        Models.Schema.Source limit,
        Models.Schema1.Source cursor,
        CancellationToken cancellationToken,
        ValidationMode validationMode,
        ValidationMode responseValidationMode)
        => throw new NotSupportedException();

    public ValueTask<GetMembershipResponse> GetMembershipAsync(
        Models.JsonUuid.Source xTenantId,
        Models.JsonUuid.Source id,
        CancellationToken cancellationToken,
        ValidationMode validationMode,
        ValidationMode responseValidationMode)
        => throw new NotSupportedException();

    public ValueTask<UpdateMembershipResponse> UpdateMembershipAsync(
        Models.JsonUuid.Source xTenantId,
        Models.JsonUuid.Source id,
        Models.Schema2.Source ifMatch,
        Models.UpdateMembership.Source body,
        CancellationToken cancellationToken,
        ValidationMode validationMode,
        ValidationMode responseValidationMode)
        => throw new NotSupportedException();

    public ValueTask<UpdateMembershipResponse> UpdateMembershipAsync<TContext>(
        Models.JsonUuid.Source xTenantId,
        Models.JsonUuid.Source id,
        Models.Schema2.Source ifMatch,
        Models.UpdateMembership.Source<TContext> body,
        CancellationToken cancellationToken,
        ValidationMode validationMode,
        ValidationMode responseValidationMode)
        where TContext : allows ref struct
        => throw new NotSupportedException();

    public ValueTask<ListInvitesResponse> ListInvitesAsync(
        Models.JsonUuid.Source xTenantId,
        Models.Schema.Source limit,
        Models.Schema1.Source cursor,
        CancellationToken cancellationToken,
        ValidationMode validationMode,
        ValidationMode responseValidationMode)
        => throw new NotSupportedException();

    public ValueTask<CreateInviteResponse> CreateInviteAsync(
        Models.JsonUuid.Source xTenantId,
        Models.CreateInvite.Source body,
        CancellationToken cancellationToken,
        ValidationMode validationMode,
        ValidationMode responseValidationMode)
        => throw new NotSupportedException();

    public ValueTask<CreateInviteResponse> CreateInviteAsync<TContext>(
        Models.JsonUuid.Source xTenantId,
        Models.CreateInvite.Source<TContext> body,
        CancellationToken cancellationToken,
        ValidationMode validationMode,
        ValidationMode responseValidationMode)
        where TContext : allows ref struct
        => throw new NotSupportedException();

    public ValueTask<RevokeInviteResponse> RevokeInviteAsync(
        Models.JsonUuid.Source xTenantId,
        Models.JsonUuid.Source id,
        CancellationToken cancellationToken,
        ValidationMode validationMode,
        ValidationMode responseValidationMode)
        => throw new NotSupportedException();

    public ValueTask<AcceptInviteResponse> AcceptInviteAsync(
        Models.AcceptInvite.Source body,
        CancellationToken cancellationToken,
        ValidationMode validationMode,
        ValidationMode responseValidationMode)
        => throw new NotSupportedException();

    public ValueTask<AcceptInviteResponse> AcceptInviteAsync<TContext>(
        Models.AcceptInvite.Source<TContext> body,
        CancellationToken cancellationToken,
        ValidationMode validationMode,
        ValidationMode responseValidationMode)
        where TContext : allows ref struct
        => throw new NotSupportedException();

    public ValueTask<ListContactsResponse> ListContactsAsync(
        Models.JsonUuid.Source xTenantId,
        Models.Schema.Source limit,
        Models.Schema1.Source cursor,
        Models.GetApiV1ContactsQ.Source q,
        Models.JsonUuid.Source tagId,
        Models.JsonDateTime.Source updatedSince,
        CancellationToken cancellationToken,
        ValidationMode validationMode,
        ValidationMode responseValidationMode)
        => throw new NotSupportedException();

    public ValueTask<CreateContactResponse> CreateContactAsync(
        Models.JsonUuid.Source xTenantId,
        Models.CreateContact.Source body,
        Models.PostApiV1ContactsIfMatch.Source ifMatch,
        Models.PostApiV1ContactsXContactId.Source xContactId,
        CancellationToken cancellationToken,
        ValidationMode validationMode,
        ValidationMode responseValidationMode)
        => throw new NotSupportedException();

    public ValueTask<CreateContactResponse> CreateContactAsync<TContext>(
        Models.JsonUuid.Source xTenantId,
        Models.CreateContact.Source<TContext> body,
        Models.PostApiV1ContactsIfMatch.Source ifMatch,
        Models.PostApiV1ContactsXContactId.Source xContactId,
        CancellationToken cancellationToken,
        ValidationMode validationMode,
        ValidationMode responseValidationMode)
        where TContext : allows ref struct
        => throw new NotSupportedException();

    public ValueTask<GetContactResponse> GetContactAsync(
        Models.JsonUuid.Source xTenantId,
        Models.JsonUuid.Source id,
        CancellationToken cancellationToken,
        ValidationMode validationMode,
        ValidationMode responseValidationMode)
        => throw new NotSupportedException();

    public ValueTask<SoftDeleteContactResponse> SoftDeleteContactAsync(
        Models.JsonUuid.Source xTenantId,
        Models.JsonUuid.Source id,
        Models.Schema2.Source ifMatch,
        CancellationToken cancellationToken,
        ValidationMode validationMode,
        ValidationMode responseValidationMode)
        => throw new NotSupportedException();

    public ValueTask<UpdateContactResponse> UpdateContactAsync(
        Models.JsonUuid.Source xTenantId,
        Models.JsonUuid.Source id,
        Models.Schema2.Source ifMatch,
        Models.UpdateContact.Source body,
        CancellationToken cancellationToken,
        ValidationMode validationMode,
        ValidationMode responseValidationMode)
        => throw new NotSupportedException();

    public ValueTask<UpdateContactResponse> UpdateContactAsync<TContext>(
        Models.JsonUuid.Source xTenantId,
        Models.JsonUuid.Source id,
        Models.Schema2.Source ifMatch,
        Models.UpdateContact.Source<TContext> body,
        CancellationToken cancellationToken,
        ValidationMode validationMode,
        ValidationMode responseValidationMode)
        where TContext : allows ref struct
        => throw new NotSupportedException();

    public ValueTask<ListTagsResponse> ListTagsAsync(
        Models.JsonUuid.Source xTenantId,
        Models.Schema.Source limit,
        Models.Schema1.Source cursor,
        CancellationToken cancellationToken,
        ValidationMode validationMode,
        ValidationMode responseValidationMode)
        => throw new NotSupportedException();

    public ValueTask<CreateTagResponse> CreateTagAsync(
        Models.JsonUuid.Source xTenantId,
        Models.CreateTag.Source body,
        CancellationToken cancellationToken,
        ValidationMode validationMode,
        ValidationMode responseValidationMode)
        => throw new NotSupportedException();

    public ValueTask<CreateTagResponse> CreateTagAsync<TContext>(
        Models.JsonUuid.Source xTenantId,
        Models.CreateTag.Source<TContext> body,
        CancellationToken cancellationToken,
        ValidationMode validationMode,
        ValidationMode responseValidationMode)
        where TContext : allows ref struct
        => throw new NotSupportedException();

    public ValueTask<ListContactTagsResponse> ListContactTagsAsync(
        Models.JsonUuid.Source xTenantId,
        Models.JsonUuid.Source id,
        Models.Schema.Source limit,
        Models.Schema1.Source cursor,
        CancellationToken cancellationToken,
        ValidationMode validationMode,
        ValidationMode responseValidationMode)
        => throw new NotSupportedException();

    public ValueTask<AddContactTagResponse> AddContactTagAsync(
        Models.JsonUuid.Source xTenantId,
        Models.JsonUuid.Source id,
        Models.JsonUuid.Source tagId,
        Models.Schema2.Source ifMatch,
        CancellationToken cancellationToken,
        ValidationMode validationMode,
        ValidationMode responseValidationMode)
        => throw new NotSupportedException();

    public ValueTask<RemoveContactTagResponse> RemoveContactTagAsync(
        Models.JsonUuid.Source xTenantId,
        Models.JsonUuid.Source id,
        Models.JsonUuid.Source tagId,
        Models.Schema2.Source ifMatch,
        CancellationToken cancellationToken,
        ValidationMode validationMode,
        ValidationMode responseValidationMode)
        => throw new NotSupportedException();

    public ValueTask<ListCustomFieldsResponse> ListCustomFieldsAsync(
        Models.JsonUuid.Source xTenantId,
        Models.Schema.Source limit,
        Models.Schema1.Source cursor,
        CancellationToken cancellationToken,
        ValidationMode validationMode,
        ValidationMode responseValidationMode)
        => throw new NotSupportedException();

    public ValueTask<CreateCustomFieldResponse> CreateCustomFieldAsync(
        Models.JsonUuid.Source xTenantId,
        Models.CreateField.Source body,
        CancellationToken cancellationToken,
        ValidationMode validationMode,
        ValidationMode responseValidationMode)
        => throw new NotSupportedException();

    public ValueTask<CreateCustomFieldResponse> CreateCustomFieldAsync<TContext>(
        Models.JsonUuid.Source xTenantId,
        Models.CreateField.Source<TContext> body,
        CancellationToken cancellationToken,
        ValidationMode validationMode,
        ValidationMode responseValidationMode)
        where TContext : allows ref struct
        => throw new NotSupportedException();

    public ValueTask<GetContactFieldResponse> GetContactFieldAsync(
        Models.JsonUuid.Source xTenantId,
        Models.JsonUuid.Source id,
        Models.JsonUuid.Source fieldId,
        CancellationToken cancellationToken,
        ValidationMode validationMode,
        ValidationMode responseValidationMode)
        => throw new NotSupportedException();

    public ValueTask<SetContactFieldResponse> SetContactFieldAsync(
        Models.JsonUuid.Source xTenantId,
        Models.JsonUuid.Source id,
        Models.JsonUuid.Source fieldId,
        Models.Schema2.Source ifMatch,
        Models.SetFieldValue.Source body,
        CancellationToken cancellationToken,
        ValidationMode validationMode,
        ValidationMode responseValidationMode)
        => throw new NotSupportedException();

    public ValueTask<SetContactFieldResponse> SetContactFieldAsync<TContext>(
        Models.JsonUuid.Source xTenantId,
        Models.JsonUuid.Source id,
        Models.JsonUuid.Source fieldId,
        Models.Schema2.Source ifMatch,
        Models.SetFieldValue.Source<TContext> body,
        CancellationToken cancellationToken,
        ValidationMode validationMode,
        ValidationMode responseValidationMode)
        where TContext : allows ref struct
        => throw new NotSupportedException();

    public ValueTask<ListTimelineResponse> ListTimelineAsync(
        Models.JsonUuid.Source xTenantId,
        Models.JsonUuid.Source id,
        Models.Schema.Source limit,
        Models.Schema1.Source cursor,
        CancellationToken cancellationToken,
        ValidationMode validationMode,
        ValidationMode responseValidationMode)
        => throw new NotSupportedException();

    public ValueTask<CreateContactNoteResponse> CreateContactNoteAsync(
        Models.JsonUuid.Source xTenantId,
        Models.JsonUuid.Source id,
        Models.Schema2.Source ifMatch,
        Models.CreateNote.Source body,
        CancellationToken cancellationToken,
        ValidationMode validationMode,
        ValidationMode responseValidationMode)
        => throw new NotSupportedException();

    public ValueTask<CreateContactNoteResponse> CreateContactNoteAsync<TContext>(
        Models.JsonUuid.Source xTenantId,
        Models.JsonUuid.Source id,
        Models.Schema2.Source ifMatch,
        Models.CreateNote.Source<TContext> body,
        CancellationToken cancellationToken,
        ValidationMode validationMode,
        ValidationMode responseValidationMode)
        where TContext : allows ref struct
        => throw new NotSupportedException();

    public ValueTask<ListIdentityLinksResponse> ListIdentityLinksAsync(
        Models.JsonUuid.Source xTenantId,
        Models.JsonUuid.Source id,
        Models.Schema.Source limit,
        Models.Schema1.Source cursor,
        CancellationToken cancellationToken,
        ValidationMode validationMode,
        ValidationMode responseValidationMode)
        => throw new NotSupportedException();

    public ValueTask<LinkIdentityResponse> LinkIdentityAsync(
        Models.JsonUuid.Source xTenantId,
        Models.JsonUuid.Source id,
        Models.CreateIdentityLink.Source body,
        CancellationToken cancellationToken,
        ValidationMode validationMode,
        ValidationMode responseValidationMode)
        => throw new NotSupportedException();

    public ValueTask<LinkIdentityResponse> LinkIdentityAsync<TContext>(
        Models.JsonUuid.Source xTenantId,
        Models.JsonUuid.Source id,
        Models.CreateIdentityLink.Source<TContext> body,
        CancellationToken cancellationToken,
        ValidationMode validationMode,
        ValidationMode responseValidationMode)
        where TContext : allows ref struct
        => throw new NotSupportedException();

    public ValueTask<UnlinkIdentityResponse> UnlinkIdentityAsync(
        Models.JsonUuid.Source xTenantId,
        Models.JsonUuid.Source id,
        Models.JsonUuid.Source linkId,
        CancellationToken cancellationToken,
        ValidationMode validationMode,
        ValidationMode responseValidationMode)
        => throw new NotSupportedException();

    public ValueTask<ListInstallationsResponse> ListInstallationsAsync(
        Models.JsonUuid.Source xTenantId,
        Models.Schema.Source limit,
        Models.Schema1.Source cursor,
        CancellationToken cancellationToken,
        ValidationMode validationMode,
        ValidationMode responseValidationMode)
        => throw new NotSupportedException();

    public ValueTask<InstallModuleResponse> InstallModuleAsync(
        Models.JsonUuid.Source xTenantId,
        Models.InstallModule.Source body,
        CancellationToken cancellationToken,
        ValidationMode validationMode,
        ValidationMode responseValidationMode)
        => throw new NotSupportedException();

    public ValueTask<InstallModuleResponse> InstallModuleAsync<TContext>(
        Models.JsonUuid.Source xTenantId,
        Models.InstallModule.Source<TContext> body,
        CancellationToken cancellationToken,
        ValidationMode validationMode,
        ValidationMode responseValidationMode)
        where TContext : allows ref struct
        => throw new NotSupportedException();

    public ValueTask<GetInstallationResponse> GetInstallationAsync(
        Models.JsonUuid.Source xTenantId,
        Models.JsonUuid.Source id,
        CancellationToken cancellationToken,
        ValidationMode validationMode,
        ValidationMode responseValidationMode)
        => throw new NotSupportedException();

    public ValueTask<UninstallModuleResponse> UninstallModuleAsync(
        Models.JsonUuid.Source xTenantId,
        Models.JsonUuid.Source id,
        Models.Schema2.Source ifMatch,
        CancellationToken cancellationToken,
        ValidationMode validationMode,
        ValidationMode responseValidationMode)
        => throw new NotSupportedException();

    public ValueTask<ChangeInstallationStateResponse> ChangeInstallationStateAsync(
        Models.JsonUuid.Source xTenantId,
        Models.JsonUuid.Source id,
        Models.Schema2.Source ifMatch,
        Models.ChangeInstallation.Source body,
        CancellationToken cancellationToken,
        ValidationMode validationMode,
        ValidationMode responseValidationMode)
        => throw new NotSupportedException();

    public ValueTask<ChangeInstallationStateResponse> ChangeInstallationStateAsync<TContext>(
        Models.JsonUuid.Source xTenantId,
        Models.JsonUuid.Source id,
        Models.Schema2.Source ifMatch,
        Models.ChangeInstallation.Source<TContext> body,
        CancellationToken cancellationToken,
        ValidationMode validationMode,
        ValidationMode responseValidationMode)
        where TContext : allows ref struct
        => throw new NotSupportedException();

    public ValueTask<ApproveInstallationResponse> ApproveInstallationAsync(
        Models.JsonUuid.Source xTenantId,
        Models.JsonUuid.Source id,
        Models.Schema2.Source ifMatch,
        Models.ApproveInstallation.Source body,
        CancellationToken cancellationToken,
        ValidationMode validationMode,
        ValidationMode responseValidationMode)
        => throw new NotSupportedException();

    public ValueTask<ApproveInstallationResponse> ApproveInstallationAsync<TContext>(
        Models.JsonUuid.Source xTenantId,
        Models.JsonUuid.Source id,
        Models.Schema2.Source ifMatch,
        Models.ApproveInstallation.Source<TContext> body,
        CancellationToken cancellationToken,
        ValidationMode validationMode,
        ValidationMode responseValidationMode)
        where TContext : allows ref struct
        => throw new NotSupportedException();

    public ValueTask<ListExternalLinksResponse> ListExternalLinksAsync(
        Models.JsonUuid.Source xTenantId,
        Models.Schema.Source limit,
        Models.Schema1.Source cursor,
        CancellationToken cancellationToken,
        ValidationMode validationMode,
        ValidationMode responseValidationMode)
        => throw new NotSupportedException();

    public ValueTask<LinkExternalIdentityResponse> LinkExternalIdentityAsync(
        Models.JsonUuid.Source xTenantId,
        Models.CreateExternalLink.Source body,
        CancellationToken cancellationToken,
        ValidationMode validationMode,
        ValidationMode responseValidationMode)
        => throw new NotSupportedException();

    public ValueTask<LinkExternalIdentityResponse> LinkExternalIdentityAsync<TContext>(
        Models.JsonUuid.Source xTenantId,
        Models.CreateExternalLink.Source<TContext> body,
        CancellationToken cancellationToken,
        ValidationMode validationMode,
        ValidationMode responseValidationMode)
        where TContext : allows ref struct
        => throw new NotSupportedException();

    public ValueTask<UnlinkExternalIdentityResponse> UnlinkExternalIdentityAsync(
        Models.JsonUuid.Source xTenantId,
        Models.JsonUuid.Source id,
        CancellationToken cancellationToken,
        ValidationMode validationMode,
        ValidationMode responseValidationMode)
        => throw new NotSupportedException();

    public ValueTask<ListUnmatchedEventsResponse> ListUnmatchedEventsAsync(
        Models.JsonUuid.Source xTenantId,
        Models.Schema.Source limit,
        Models.Schema1.Source cursor,
        CancellationToken cancellationToken,
        ValidationMode validationMode,
        ValidationMode responseValidationMode)
        => throw new NotSupportedException();

    public ValueTask<ResolveUnmatchedEventResponse> ResolveUnmatchedEventAsync(
        Models.JsonUuid.Source xTenantId,
        Models.JsonUuid.Source id,
        Models.ResolveUnmatched.Source body,
        CancellationToken cancellationToken,
        ValidationMode validationMode,
        ValidationMode responseValidationMode)
        => throw new NotSupportedException();

    public ValueTask<ResolveUnmatchedEventResponse> ResolveUnmatchedEventAsync<TContext>(
        Models.JsonUuid.Source xTenantId,
        Models.JsonUuid.Source id,
        Models.ResolveUnmatched.Source<TContext> body,
        CancellationToken cancellationToken,
        ValidationMode validationMode,
        ValidationMode responseValidationMode)
        where TContext : allows ref struct
        => throw new NotSupportedException();

    public ValueTask<ListDeadLettersResponse> ListDeadLettersAsync(
        Models.JsonUuid.Source xTenantId,
        Models.Schema.Source limit,
        Models.Schema1.Source cursor,
        CancellationToken cancellationToken,
        ValidationMode validationMode,
        ValidationMode responseValidationMode)
        => throw new NotSupportedException();

    public ValueTask<ReplayDeadLetterResponse> ReplayDeadLetterAsync(
        Models.JsonUuid.Source xTenantId,
        Models.JsonUuid.Source id,
        Models.ReplayRequest.Source body,
        CancellationToken cancellationToken,
        ValidationMode validationMode,
        ValidationMode responseValidationMode)
        => throw new NotSupportedException();

    public ValueTask<ReplayDeadLetterResponse> ReplayDeadLetterAsync<TContext>(
        Models.JsonUuid.Source xTenantId,
        Models.JsonUuid.Source id,
        Models.ReplayRequest.Source<TContext> body,
        CancellationToken cancellationToken,
        ValidationMode validationMode,
        ValidationMode responseValidationMode)
        where TContext : allows ref struct
        => throw new NotSupportedException();

    public ValueTask<IngestIntegrationEventResponse> IngestIntegrationEventAsync(
        Models.JsonUuid.Source xInstallationId,
        Models.Schema3.Source xWebhookKeyId,
        Models.Schema4.Source xEventId,
        Models.Schema5.Source xEventTimestamp,
        Models.CloudEvent.Source body,
        CancellationToken cancellationToken,
        ValidationMode validationMode,
        ValidationMode responseValidationMode)
        => throw new NotSupportedException();

    public ValueTask<IngestIntegrationEventResponse> IngestIntegrationEventAsync<TContext>(
        Models.JsonUuid.Source xInstallationId,
        Models.Schema3.Source xWebhookKeyId,
        Models.Schema4.Source xEventId,
        Models.Schema5.Source xEventTimestamp,
        Models.CloudEvent.Source<TContext> body,
        CancellationToken cancellationToken,
        ValidationMode validationMode,
        ValidationMode responseValidationMode)
        where TContext : allows ref struct
        => throw new NotSupportedException();

    public ValueTask<GetContactPanelResponse> GetContactPanelAsync(
        Models.JsonUuid.Source xTenantId,
        Models.JsonUuid.Source id,
        Models.GetApiV1ContactsByIdPanelsByPanelIdPanelId.Source panelId,
        Models.JsonUuid.Source installationId,
        CancellationToken cancellationToken,
        ValidationMode validationMode,
        ValidationMode responseValidationMode)
        => throw new NotSupportedException();

    public ValueTask<ListRulesResponse> ListRulesAsync(
        Models.JsonUuid.Source xTenantId,
        Models.Schema.Source limit,
        Models.Schema1.Source cursor,
        CancellationToken cancellationToken,
        ValidationMode validationMode,
        ValidationMode responseValidationMode)
        => throw new NotSupportedException();

    public ValueTask<CreateRuleResponse> CreateRuleAsync(
        Models.JsonUuid.Source xTenantId,
        Models.AutomationRule.Source body,
        CancellationToken cancellationToken,
        ValidationMode validationMode,
        ValidationMode responseValidationMode)
        => throw new NotSupportedException();

    public ValueTask<CreateRuleResponse> CreateRuleAsync<TContext>(
        Models.JsonUuid.Source xTenantId,
        Models.AutomationRule.Source<TContext> body,
        CancellationToken cancellationToken,
        ValidationMode validationMode,
        ValidationMode responseValidationMode)
        where TContext : allows ref struct
        => throw new NotSupportedException();

    public ValueTask<GetRuleResponse> GetRuleAsync(
        Models.JsonUuid.Source xTenantId,
        Models.JsonUuid.Source id,
        CancellationToken cancellationToken,
        ValidationMode validationMode,
        ValidationMode responseValidationMode)
        => throw new NotSupportedException();

    public ValueTask<PublishRuleRevisionResponse> PublishRuleRevisionAsync(
        Models.JsonUuid.Source xTenantId,
        Models.JsonUuid.Source id,
        Models.Schema2.Source ifMatch,
        Models.AutomationRule.Source body,
        CancellationToken cancellationToken,
        ValidationMode validationMode,
        ValidationMode responseValidationMode)
        => throw new NotSupportedException();

    public ValueTask<PublishRuleRevisionResponse> PublishRuleRevisionAsync<TContext>(
        Models.JsonUuid.Source xTenantId,
        Models.JsonUuid.Source id,
        Models.Schema2.Source ifMatch,
        Models.AutomationRule.Source<TContext> body,
        CancellationToken cancellationToken,
        ValidationMode validationMode,
        ValidationMode responseValidationMode)
        where TContext : allows ref struct
        => throw new NotSupportedException();

    public ValueTask<SetRuleStatusResponse> SetRuleStatusAsync(
        Models.JsonUuid.Source xTenantId,
        Models.JsonUuid.Source id,
        Models.Schema2.Source ifMatch,
        Models.RuleStatus.Source body,
        CancellationToken cancellationToken,
        ValidationMode validationMode,
        ValidationMode responseValidationMode)
        => throw new NotSupportedException();

    public ValueTask<SetRuleStatusResponse> SetRuleStatusAsync<TContext>(
        Models.JsonUuid.Source xTenantId,
        Models.JsonUuid.Source id,
        Models.Schema2.Source ifMatch,
        Models.RuleStatus.Source<TContext> body,
        CancellationToken cancellationToken,
        ValidationMode validationMode,
        ValidationMode responseValidationMode)
        where TContext : allows ref struct
        => throw new NotSupportedException();

    public ValueTask<ListExecutionsResponse> ListExecutionsAsync(
        Models.JsonUuid.Source xTenantId,
        Models.Schema.Source limit,
        Models.Schema1.Source cursor,
        CancellationToken cancellationToken,
        ValidationMode validationMode,
        ValidationMode responseValidationMode)
        => throw new NotSupportedException();

    public ValueTask<GetExecutionResponse> GetExecutionAsync(
        Models.JsonUuid.Source xTenantId,
        Models.JsonUuid.Source id,
        CancellationToken cancellationToken,
        ValidationMode validationMode,
        ValidationMode responseValidationMode)
        => throw new NotSupportedException();

    public ValueTask<ListActionRunsResponse> ListActionRunsAsync(
        Models.JsonUuid.Source xTenantId,
        Models.JsonUuid.Source id,
        Models.Schema.Source limit,
        Models.Schema1.Source cursor,
        CancellationToken cancellationToken,
        ValidationMode validationMode,
        ValidationMode responseValidationMode)
        => throw new NotSupportedException();

    public ValueTask<ListAuditResponse> ListAuditAsync(
        Models.JsonUuid.Source xTenantId,
        Models.Schema.Source limit,
        Models.Schema1.Source cursor,
        CancellationToken cancellationToken,
        ValidationMode validationMode,
        ValidationMode responseValidationMode)
        => throw new NotSupportedException();
}
