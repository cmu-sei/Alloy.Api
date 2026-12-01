// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license. See LICENSE.md in the project root for license information.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Alloy.Api.Data.Models;
using Alloy.Api.Infrastructure;
using Alloy.Api.Infrastructure.Extensions;
using Crucible.Api.Testing;
using Microsoft.Extensions.Logging.Abstractions;
using Player.Api.Client;

namespace Alloy.Api.Tests.Infrastructure.Extensions;

/// <summary>
/// Cloning a template's View for an event, over the real generated client and a scripted Player: the
/// participants join the View's participant team, and the configured service accounts, such as Caster's
/// Terraform provider, are handed to Player on the clone request so Player puts them on its admin team.
/// </summary>
public class PlayerApiExtensionsTests
{
    private const string Player = "https://player.test";

    private static readonly Guid AdminRoleId = Guid.NewGuid();
    private static readonly Guid MemberRoleId = Guid.NewGuid();

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly Guid _templateViewId = Guid.NewGuid();
    private readonly Guid _cloneId = Guid.NewGuid();
    private readonly Guid _adminTeamId = Guid.NewGuid();
    private readonly Guid _memberTeamId = Guid.NewGuid();
    private readonly Guid _ownerId = Guid.NewGuid();
    private readonly Guid _serviceUserId = Guid.NewGuid();

    [Fact]
    public async Task Without_service_users_only_the_participants_join_the_clone()
    {
        var player = ScriptedPlayer();

        var result = await Create(player, serviceUserIds: []);

        Assert.True(result.IsSuccess, $"{result.Summary}: {result.Detail}");
        Assert.Equal([$"api/teams/{_memberTeamId}/users/{_ownerId}"], Joins(player));
        Assert.Empty(CloneAdminUserIds(player));
    }

    [Fact]
    public async Task Service_users_are_handed_to_Player_on_the_clone_request_and_not_joined_by_Alloy()
    {
        var player = ScriptedPlayer();

        var result = await Create(player, serviceUserIds: [_serviceUserId, _serviceUserId]);

        Assert.True(result.IsSuccess, $"{result.Summary}: {result.Detail}");
        Assert.Equal([_serviceUserId], CloneAdminUserIds(player));
        Assert.Equal([$"api/teams/{_memberTeamId}/users/{_ownerId}"], Joins(player));
    }

    [Fact]
    public async Task A_service_user_Player_has_never_seen_is_created_before_the_clone_is_requested()
    {
        var player = ScriptedPlayer(unknownUserId: _serviceUserId);

        var result = await Create(player, serviceUserIds: [_serviceUserId]);

        Assert.True(result.IsSuccess, $"{result.Summary}: {result.Detail}");
        var order = player.Sent.Select(x => $"{x.Method} {x.Path}").ToList();
        Assert.True(
            order.IndexOf("POST api/users") < order.IndexOf($"POST api/views/{_templateViewId}/clone"),
            string.Join(", ", order));
    }

    [Fact]
    public async Task A_service_user_lookup_that_fails_stops_the_launch_before_any_view_is_cloned()
    {
        var player = new StubHttpMessageHandler()
            .Answers($"GET api/users/{_serviceUserId}", HttpStatusCode.InternalServerError)
            .RefusesUnmatched();

        var result = await Create(player, serviceUserIds: [_serviceUserId]);

        Assert.False(result.IsSuccess);
        Assert.DoesNotContain(player.Sent, x => x.Method == HttpMethod.Post);
    }

    [Fact]
    public async Task A_service_user_another_launch_just_created_does_not_fail_this_one_even_though_Player_answers_a_duplicate_with_a_server_error()
    {
        var player = ScriptedPlayer(unknownUserId: _serviceUserId, createUserStatus: HttpStatusCode.InternalServerError);

        var result = await Create(player, serviceUserIds: [_serviceUserId]);

        Assert.True(result.IsSuccess, $"{result.Summary}: {result.Detail}");
        Assert.Equal([_serviceUserId], CloneAdminUserIds(player));
    }

    [Fact]
    public async Task A_service_user_that_cannot_be_created_and_is_not_there_fails_the_launch()
    {
        var player = new StubHttpMessageHandler()
            .Answers($"GET api/users/{_serviceUserId}", HttpStatusCode.NotFound)
            .Answers("POST api/users", HttpStatusCode.InternalServerError)
            .RefusesUnmatched();

        var result = await Create(player, serviceUserIds: [_serviceUserId]);

        // the create error (a 500, which is worth retrying) is reported, not the lookup's 404
        Assert.False(result.IsSuccess);
        Assert.False(result.IsPermanent);
        Assert.DoesNotContain(player.Sent, x => x.Path.EndsWith("/clone", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_template_whose_teams_have_no_admin_team_still_launches()
    {
        var player = ScriptedPlayer(withAdminTeam: false);

        var result = await Create(player, serviceUserIds: [_serviceUserId]);

        Assert.True(result.IsSuccess, $"{result.Summary}: {result.Detail}");
    }

    private Task<ApiCallResult<Guid>> Create(StubHttpMessageHandler player, IReadOnlyCollection<Guid> serviceUserIds) =>
        PlayerApiExtensions.CreatePlayerViewAsync(
            Client(player),
            new EventEntity { Id = Guid.NewGuid(), UserId = _ownerId, Username = "owner" },
            new EventTemplateEntity { Id = Guid.NewGuid(), Name = "template", ViewId = _templateViewId },
            [],
            serviceUserIds,
            NullLogger.Instance,
            Ct);

    private StubHttpMessageHandler ScriptedPlayer(bool withAdminTeam = true, Guid? unknownUserId = null, HttpStatusCode createUserStatus = HttpStatusCode.Created)
    {
        var teams = new List<Team>
        {
            new() { Id = _memberTeamId, Name = "Blue", RoleId = MemberRoleId, Permissions = [] },
        };
        if (withAdminTeam)
            teams.Add(new Team { Id = _adminTeamId, Name = "Admin", RoleId = AdminRoleId, Permissions = [] });

        var player = new StubHttpMessageHandler()
            .AnswersJson($"POST api/views/{_templateViewId}/*", JsonSerializer.Serialize(new View { Id = _cloneId }, Json), HttpStatusCode.Created)
            .Answers($"GET api/views/{_cloneId}/teams", teams)
            .Answers("GET api/team-roles", Roles())
            .Answers("POST api/teams/*/users/*", HttpStatusCode.OK)
            .Answers($"DELETE api/views/{_cloneId}", HttpStatusCode.NoContent);

        if (unknownUserId is { } unknown)
            player.AnswersOnce($"GET api/users/{unknown}", HttpStatusCode.NotFound)
                  .AnswersJson("POST api/users", JsonSerializer.Serialize(new User { Id = unknown }, Json), createUserStatus);

        return player.Answers("GET api/users/*", new User()).RefusesUnmatched();
    }

    private static List<Guid> CloneAdminUserIds(StubHttpMessageHandler player)
    {
        var clone = player.Sent.Single(x => x.Method == HttpMethod.Post && x.Path.EndsWith("/clone", StringComparison.Ordinal));
        using var body = JsonDocument.Parse(clone.Body);
        return body.RootElement.TryGetProperty("adminUserIds", out var ids) && ids.ValueKind == JsonValueKind.Array
            ? [.. ids.EnumerateArray().Select(x => x.GetGuid())]
            : [];
    }

    private static List<TeamRole> Roles() =>
    [
        new() { Id = AdminRoleId, Name = "View Admin", AllPermissions = true, Permissions = [] },
        new() { Id = MemberRoleId, Name = "View Member", AllPermissions = false, Permissions = [] },
    ];

    private static List<string> Joins(StubHttpMessageHandler player) =>
        [.. player.Sent.Where(x => x.Method == HttpMethod.Post && x.Path.StartsWith("api/teams/", StringComparison.Ordinal)).Select(x => x.Path)];

    private static PlayerApiClient Client(StubHttpMessageHandler player) =>
        new(new HttpClient(player) { BaseAddress = new Uri(Player) });
}
