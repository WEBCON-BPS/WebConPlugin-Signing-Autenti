using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using WebCon.Plugins.Signing.Autenti.Api;
using WebCon.Plugins.Signing.Autenti.Api.Models;
using WebCon.WorkFlow.SDK.ActionPlugins;
using WebCon.WorkFlow.SDK.ActionPlugins.Model;
using WebCon.WorkFlow.SDK.Documents.Model;
using WebCon.WorkFlow.SDK.Documents.Model.ItemLists;
using WebCon.WorkFlow.SDK.Exceptions;
using WebCon.WorkFlow.SDK.Tools.Data;

namespace WebCon.Plugins.Signing.Autenti.SignLink;

public class GetSignLink : CustomAction<GetSignLinkConfig>
{
    public override async Task RunAsync(RunCustomActionParams args)
    {
        try
        {
            var clientProvider = new AutentiClientProvider(new ConnectionsHelper(args.Context), Configuration.Authorization, args.Context.PluginLogger);
            var authenticatedClient = await clientProvider.GetAuthenticatedClientAsync();
            using var httpClient = new AutentiHttpClient(authenticatedClient, args.Context.PluginLogger);

            var documentId = args.Context.CurrentDocument.GetFieldValue(Configuration.Input.AutentiIDField)?.ToString();
            Validate(documentId);

            if(Configuration.Input.ActionMode == SignLinkActionMode.List)
            {
                await GetLinksForListAsync(httpClient, documentId, args.Context);
            }
            else
            {
                await GetLinksForFieldAsync(httpClient, documentId, args);
            }           
        }
        catch (Exception ex)
        {
            args.Context.PluginLogger.AppendInfo($"Error during getting api link: {ex}");
            args.HasErrors = true;
            args.Message = ex.Message;
        }
    }

    private async  Task GetLinksForListAsync(AutentiHttpClient httpClient, string documentId, ActionContextInfo context)
    {
        var list = context.CurrentDocument.ItemsLists.GetByID(Configuration.Response.RecipientsListMapper.ItemListId);
        context.PluginLogger.AppendDebug($"Updating item list {Configuration.Response.RecipientsListMapper.ItemListId}");


        var outOfTurn = GetRecipientsOutOfTurn(list.Rows);

        foreach (var row in list.Rows)
        {
            if (IsRole(row, AutentiRoles.Viewer))
            {
                context.PluginLogger.AppendInfo($"Recipient in row {row.ID} has the {AutentiRoles.Viewer} role, skipping - Autenti does not provide a link for this role");
                continue;
            }

            if (outOfTurn.Contains(row.ID))
            {
                context.PluginLogger.AppendInfo($"Recipient in row {row.ID} is not the first in signing order, skipping");
                continue;
            }

            var email = row.GetCellValue(Configuration.Response.RecipientsListMapper.Email)?.ToString();
            if (string.IsNullOrEmpty(email))
            {
                context.PluginLogger.AppendInfo($"No email found in row {row.ID}, skipping");
                continue;
            }

            var link = await GetLinkAsync(httpClient, documentId, email, context);
            await row.SetCellValueAsync(Configuration.Response.RecipientsListMapper.SignatureLink, link);
        }
    }

    // Signers and approvers with a signing order act one by one - only the first not completed of them can get a link,
    // so all the others are returned. Recipients without a signing order and other roles are not limited.
    private HashSet<long> GetRecipientsOutOfTurn(ItemRowDataCollection rows)
    {
        if (!Configuration.Response.RecipientsListMapper.SignatureStatus.HasValue)
            return [];

        var ordered = rows
            .Where(x => IsRole(x, AutentiRoles.Signer) || IsRole(x, AutentiRoles.Approver))
            .Where(x => GetSigningOrder(x).HasValue)
            .OrderBy(GetSigningOrder)
            .ToList();

        var current = ordered.FirstOrDefault(x => !string.Equals(GetStatus(x), AutentiStatuses.Completed, StringComparison.OrdinalIgnoreCase));
        return ordered.Where(x => x.ID != current?.ID).Select(x => x.ID).ToHashSet();
    }

    private string GetStatus(ItemRowData row)
        => row.GetCellValue(Configuration.Response.RecipientsListMapper.SignatureStatus.Value)?.ToString();

    private decimal? GetSigningOrder(ItemRowData row)
    {
        var columnId = Configuration.Response.RecipientsListMapper.SigningOrder;
        if (!columnId.HasValue)
            return null;

        var value = row.GetCellValue(columnId.Value);
        return value is null or "" ? null : Convert.ToDecimal(value, CultureInfo.InvariantCulture);
    }

    private async Task GetLinksForFieldAsync(AutentiHttpClient httpClient, string documentId, RunCustomActionParams args)
    {
       var link = await GetLinkAsync(httpClient, documentId, Configuration.Input.UserEmail, args.Context);

        if (Configuration.Input.ActionMode == SignLinkActionMode.Field)
            await args.Context.CurrentDocument.SetFieldValueAsync(Configuration.Response.LinkField.Value, link);
        else if (Configuration.Input.ActionMode == SignLinkActionMode.Redirect)
        {
            base.CustomJavascript  = $"window.open('{link}', '_blank').focus();";
        }       
    }

    private bool IsRole(ItemRowData row, string roleName)
        => string.Equals(GetRole(row), roleName, StringComparison.OrdinalIgnoreCase);

    private string GetRole(ItemRowData row)
    {
        var roleColumnId = Configuration.Response.RecipientsListMapper.Role;
        if (!roleColumnId.HasValue)
            return null;

        return row.GetCellValue(roleColumnId.Value, EntityValueFormat.PairID)?.ToString();
    }

    private async Task<string> GetLinkAsync(AutentiHttpClient httpClient, string documentId, string email, ActionContextInfo context)
    {
        try
        {
            var apiLinks = await httpClient.GetApiLinksAsync(documentId, email);
            return apiLinks?.FirstOrDefault()?.Attributes?.HttpRequest?.Uri;
        }
        catch (AutentiApiException ex) {

            context.PluginLogger.AppendInfo(ex.Message);
            throw new SDKArgumentException("Unable to download link to the signature, check the document's status");
        }      
    }

    private void Validate(string documentId)
    {
        
        if (string.IsNullOrEmpty(documentId))
            throw new SDKArgumentException("No document ID found in the specified field.");

        if (string.IsNullOrEmpty(Configuration.Input.UserEmail) && Configuration.Input.ActionMode != SignLinkActionMode.List)
            throw new SDKArgumentException("No email specified.");
    }
}