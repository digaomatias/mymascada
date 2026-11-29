using Riok.Mapperly.Abstractions;
using MyMascada.Application.Features.Transactions.DTOs;
using MyMascada.Domain.Entities;

namespace MyMascada.Application.Features.Transactions.Mappings;

[Mapper]
public static partial class TransactionMapper
{
    // Transaction -> TransactionDto (for lists)
    public static TransactionDto ToDto(Transaction transaction)
    {
        var dto = TransactionToDtoGenerated(transaction);
        dto.AccountName = transaction.Account?.Name ?? string.Empty;
        dto.Currency = transaction.Account?.Currency;
        dto.CategoryName = transaction.Category?.Name;
        dto.CategoryColor = transaction.Category?.Color;
        // Splits are only populated when the navigation was eagerly loaded
        // (single-transaction read path); list queries leave it null.
        var activeSplits = transaction.Splits?
            .Where(s => !s.IsDeleted)
            .ToList();
        dto.Splits = activeSplits is { Count: > 0 }
            ? activeSplits.Select(ToSplitDto).ToList()
            : null;
        return dto;
    }

    [MapperIgnoreTarget(nameof(TransactionDto.AccountName))]
    [MapperIgnoreTarget(nameof(TransactionDto.Currency))]
    [MapperIgnoreTarget(nameof(TransactionDto.CategoryName))]
    [MapperIgnoreTarget(nameof(TransactionDto.CategoryColor))]
    [MapperIgnoreTarget(nameof(TransactionDto.Splits))]
    private static partial TransactionDto TransactionToDtoGenerated(Transaction transaction);

    // Transaction -> TransactionDetailDto (for single view)
    public static TransactionDetailDto ToDetailDto(Transaction transaction)
    {
        var dto = TransactionToDetailDtoGenerated(transaction);
        dto.TransactionType = transaction.GetEffectiveType().ToString();
        dto.Status = transaction.Status.ToString();
        dto.Source = transaction.Source.ToString();
        dto.Tags = string.IsNullOrEmpty(transaction.Tags)
            ? new List<string>()
            : transaction.Tags
                .Split(',', StringSplitOptions.RemoveEmptyEntries)
                .Select(t => t.Trim())
                .Where(t => t.Length > 0)
                .ToList();
        dto.AccountName = transaction.Account?.Name ?? string.Empty;
        dto.AccountType = transaction.Account?.Type.ToString() ?? string.Empty;
        dto.Currency = transaction.Account?.Currency ?? string.Empty;
        dto.CategoryName = transaction.Category?.Name;
        dto.CategoryColor = transaction.Category?.Color;
        dto.CategoryIcon = transaction.Category?.Icon;
        dto.RelatedAccountName = transaction.RelatedTransaction?.Account?.Name;
        // Same defensive filtering as ToDto: the global query filter on
        // TransactionSplit means EF never loads soft-deleted splits, but keep the
        // two mappers consistent in case a caller materializes them another way.
        var activeDetailSplits = transaction.Splits?
            .Where(s => !s.IsDeleted)
            .ToList();
        dto.Splits = activeDetailSplits is { Count: > 0 }
            ? activeDetailSplits.Select(ToSplitDto).ToList()
            : null;
        return dto;
    }

    [MapperIgnoreTarget(nameof(TransactionDetailDto.TransactionType))]
    [MapperIgnoreTarget(nameof(TransactionDetailDto.Status))]
    [MapperIgnoreTarget(nameof(TransactionDetailDto.Source))]
    [MapperIgnoreTarget(nameof(TransactionDetailDto.Tags))]
    [MapperIgnoreTarget(nameof(TransactionDetailDto.AccountName))]
    [MapperIgnoreTarget(nameof(TransactionDetailDto.AccountType))]
    [MapperIgnoreTarget(nameof(TransactionDetailDto.Currency))]
    [MapperIgnoreTarget(nameof(TransactionDetailDto.CategoryName))]
    [MapperIgnoreTarget(nameof(TransactionDetailDto.CategoryColor))]
    [MapperIgnoreTarget(nameof(TransactionDetailDto.CategoryIcon))]
    [MapperIgnoreTarget(nameof(TransactionDetailDto.RelatedAccountName))]
    [MapperIgnoreTarget(nameof(TransactionDetailDto.Splits))]
    private static partial TransactionDetailDto TransactionToDetailDtoGenerated(Transaction transaction);

    // TransactionSplit -> TransactionSplitDto
    public static TransactionSplitDto ToSplitDto(TransactionSplit split)
    {
        var dto = SplitToDtoGenerated(split);
        dto.CategoryName = split.Category?.Name ?? string.Empty;
        dto.CategoryColor = split.Category?.Color;
        return dto;
    }

    [MapperIgnoreTarget(nameof(TransactionSplitDto.CategoryName))]
    [MapperIgnoreTarget(nameof(TransactionSplitDto.CategoryColor))]
    private static partial TransactionSplitDto SplitToDtoGenerated(TransactionSplit split);

    // Note: CreateTransactionDto -> Transaction and UpdateTransactionDto -> Transaction mappings
    // are intentionally NOT included here. Those mappings contained business logic (amount sign-flipping
    // based on type, enum parsing, setting Source=Manual, IsReviewed=true) that belongs in command
    // handlers, not in a mapping layer. The handlers already perform this logic manually.
}
