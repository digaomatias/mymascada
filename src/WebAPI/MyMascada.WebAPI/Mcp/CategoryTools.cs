using System.ComponentModel;
using ModelContextProtocol.Server;
using MyMascada.Application.Common.Interfaces;
using MyMascada.Application.Features.Categories.Commands;
using MyMascada.Application.Features.Categories.DTOs;

namespace MyMascada.WebAPI.Mcp;

public sealed class CategoryTools(McpToolContext context, ICategoryRepository categories)
{
    [McpServerTool(Name = "list_categories", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false,
        UseStructuredContent = true)]
    [Description("List categories available to the authenticated user. Use parentCategoryId to identify hierarchy and canonicalKey to identify seeded categories.")]
    public async Task<McpPage<McpCategory>> ListAsync(bool includeSystem = true, bool includeInactive = false,
        int page = 1, int pageSize = 50, CancellationToken cancellationToken = default)
    {
        McpValidation.Page(page, pageSize);
        var rows = await categories.GetPageAsync(context.UserId, includeSystem, includeInactive,
            (page - 1) * pageSize, pageSize + 1, cancellationToken);
        var items = rows.Take(pageSize).Select(c => new McpCategory(
            c.Id, c.Name, c.Description, c.CanonicalKey, c.Color, c.Icon, c.ParentCategoryId,
            c.SortOrder, c.IsActive, c.IsSystemCategory)).ToArray();
        return new(items, page, pageSize, rows.Count > pageSize);
    }

    [McpServerTool(Name = "create_category", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = false,
        UseStructuredContent = true)]
    [Description("Create a personal category. Parent category, if supplied, must be accessible.")]
    public async Task<McpCategory> CreateAsync(McpCategoryFields category, CancellationToken cancellationToken)
    {
        Validate(category);
        var created = await context.Sender.Send(new CreateCategoryCommand
        {
            UserId = context.UserId, Name = category.Name, Description = category.Description, Color = category.Color,
            Icon = category.Icon, SortOrder = category.SortOrder, ParentCategoryId = category.ParentCategoryId
        }, cancellationToken);
        return McpCategory.From(created);
    }

    [McpServerTool(Name = "update_category", ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = false,
        UseStructuredContent = true)]
    [Description("Replace metadata on a personal category. Omitted optional fields are cleared. A null parent makes this a root category. System categories cannot be updated.")]
    public async Task<McpCategory> UpdateAsync(int categoryId, McpCategoryFields category, bool isActive,
        CancellationToken cancellationToken)
    {
        McpValidation.PositiveId(categoryId);
        Validate(category);
        var userId = context.UserId;
        McpValidation.Require(await categories.ExistsAsync(categoryId, userId), "notFound");
        var updated = await context.Sender.Send(new UpdateCategoryCommand
        {
            UserId = userId, Id = categoryId, Name = category.Name, Description = category.Description,
            Color = category.Color, Icon = category.Icon, SortOrder = category.SortOrder, IsActive = isActive,
            ParentCategoryId = category.ParentCategoryId
        }, cancellationToken);
        return McpCategory.From(updated);
    }

    private static void Validate(McpCategoryFields? category)
    {
        McpValidation.Require(category is not null, "invalidInput");
        McpValidation.Require(!string.IsNullOrWhiteSpace(category!.Name) && category.Name.Trim().Length <= 100, "name");
        McpValidation.Require(category.Description is null || category.Description.Length <= 500, "description");
        McpValidation.Require(category.Color is null ||
            (category.Color.Length == 7 && category.Color[0] == '#' &&
             category.Color.Skip(1).All(Uri.IsHexDigit)), "color");
        McpValidation.Require(category.Icon is null ||
            (category.Icon.Length <= 50 && category.Icon.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')), "icon");
        McpValidation.PositiveId(category.ParentCategoryId);
    }
}

public sealed record McpCategoryFields(
    string Name, string? Description = null, string? Color = null, string? Icon = null,
    int? ParentCategoryId = null, int SortOrder = 0);

public sealed record McpCategory(
    int Id, string Name, string? Description, string? CanonicalKey, string? Color, string? Icon,
    int? ParentCategoryId, int SortOrder, bool IsActive, bool IsSystemCategory)
{
    internal static McpCategory From(CategoryDto dto) => new(
        dto.Id, dto.Name, dto.Description, dto.CanonicalKey, dto.Color, dto.Icon,
        dto.ParentCategoryId, dto.SortOrder, dto.IsActive, dto.IsSystemCategory);
}
