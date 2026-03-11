using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Telebill.Dto.Posting;
using Telebill.Models;
using Telebill.Repositories.Posting;

namespace Telebill.Services.Posting;

public class PostingService : IPostingService
{
    private readonly IPostingRepository _repo;
    private readonly IConfiguration _config;

    private static readonly HashSet<string> DenialCarcCodes = new(StringComparer.OrdinalIgnoreCase)
    {
        "4","16","50","96","97","181","CO97","CO4","CO50"
    };

    public PostingService(IPostingRepository repo, IConfiguration config)
    {
        _repo = repo;
        _config = config;
    }

    public async Task<RemitRefDto> CreateRemitRefAsync(CreateRemitRefRequestDto dto, int currentUserID)
    {
        if (!await _repo.PayerExistsAsync(dto.PayerID))
        {
            throw new ArgumentException("PayerID does not exist");
        }

        if (dto.BatchID.HasValue && !await _repo.BatchExistsAsync(dto.BatchID.Value))
        {
            throw new ArgumentException("BatchID does not exist");
        }

        if (string.IsNullOrWhiteSpace(dto.PayloadUri))
        {
            throw new ArgumentException("PayloadUri is required");
        }

        var entity = new RemitRef
        {
            PayerId = dto.PayerID,
            BatchId = dto.BatchID,
            PayloadUri = dto.PayloadUri,
            ReceivedDate = dto.ReceivedDate.ToDateTime(TimeOnly.MinValue),
            Status = "Loaded"
        };

        entity = await _repo.CreateRemitRefAsync(entity);

        await _repo.WriteAuditLogAsync(currentUserID, "CREATE_REMIT_REF", $"RemitRef:{entity.RemitId}",
            JsonSerializer.Serialize(new { payerID = dto.PayerID, batchID = dto.BatchID, receivedDate = dto.ReceivedDate }));

        var payer = await _repo.GetPayerByIdAsync(dto.PayerID);

        return new RemitRefDto
        {
            RemitID = entity.RemitId,
            PayerID = entity.PayerId ?? dto.PayerID,
            PayerName = payer?.Name ?? string.Empty,
            BatchID = entity.BatchId,
            PayloadUri = entity.PayloadUri ?? string.Empty,
            ReceivedDate = dto.ReceivedDate,
            Status = entity.Status ?? "Loaded"
        };
    }

    public async Task<RemitRefListResponseDto> GetRemitRefsAsync(int? payerID, string? status, DateOnly? dateFrom, DateOnly? dateTo, int page, int pageSize)
    {
        pageSize = Math.Min(pageSize, 100);
        var (items, total) = await _repo.GetRemitRefsPagedAsync(payerID, status, dateFrom, dateTo, page, pageSize);
        return new RemitRefListResponseDto
        {
            TotalCount = total,
            RemitRefs = items.Select(r => new RemitRefDto
            {
                RemitID = r.RemitId,
                PayerID = r.PayerId ?? 0,
                PayerName = r.Payer?.Name ?? string.Empty,
                BatchID = r.BatchId,
                PayloadUri = r.PayloadUri ?? string.Empty,
                ReceivedDate = DateOnly.FromDateTime(r.ReceivedDate ?? DateTime.UtcNow),
                Status = r.Status ?? string.Empty
            }).ToList()
        };
    }

    public async Task<RemitRefDto> GetRemitRefByIdAsync(int remitID)
    {
        var r = await _repo.GetRemitRefByIdAsync(remitID);
        if (r == null) throw new KeyNotFoundException("Remit not found");

        return new RemitRefDto
        {
            RemitID = r.RemitId,
            PayerID = r.PayerId ?? 0,
            PayerName = r.Payer?.Name ?? string.Empty,
            BatchID = r.BatchId,
            PayloadUri = r.PayloadUri ?? string.Empty,
            ReceivedDate = DateOnly.FromDateTime(r.ReceivedDate ?? DateTime.UtcNow),
            Status = r.Status ?? string.Empty
        };
    }

    public async Task<RemitRefDto> UpdateRemitRefStatusAsync(int remitID, UpdateRemitRefStatusRequestDto dto, int currentUserID)
    {
        var r = await _repo.GetRemitRefByIdAsync(remitID);
        if (r == null) throw new KeyNotFoundException("Remit not found");

        if (!IsValidRemitStatus(dto.Status))
        {
            throw new ArgumentException("invalid status value");
        }

        r.Status = dto.Status;
        await _repo.UpdateRemitRefAsync(r);

        await _repo.WriteAuditLogAsync(currentUserID, "UPDATE_REMIT_STATUS", $"RemitRef:{remitID}",
            JsonSerializer.Serialize(new { newStatus = dto.Status }));

        return await GetRemitRefByIdAsync(remitID);
    }

    public async Task<PostingResultDto> CreatePaymentPostAsync(CreatePaymentPostRequestDto dto, int currentUserID)
    {
        var claim = await _repo.GetClaimByIdAsync(dto.ClaimID);
        if (claim == null) throw new KeyNotFoundException("Claim not found");

        var oldStatus = claim.ClaimStatus ?? string.Empty;
        if (!string.Equals(oldStatus, "Accepted", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(oldStatus, "PartiallyPaid", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("Payments can only be posted on Accepted or PartiallyPaid claims");
        }

        if (dto.AmountPaid < 0m) throw new ArgumentException("AmountPaid cannot be negative");

        decimal referenceAmount;
        ClaimLine? claimLine = null;
        if (dto.ClaimLineID.HasValue)
        {
            claimLine = await _repo.GetClaimLineByIdAsync(dto.ClaimLineID.Value);
            if (claimLine == null) throw new KeyNotFoundException("Claim line not found");
            if (claimLine.ClaimId != dto.ClaimID) throw new ArgumentException("ClaimLine does not belong to this claim");
            referenceAmount = claimLine.ChargeAmount ?? 0m;
        }
        else
        {
            referenceAmount = claim.TotalCharge ?? 0m;
        }

        var totalAdjustments = dto.Adjustments.Sum(a => a.Amount);
        var difference = Math.Abs(referenceAmount - (dto.AmountPaid + totalAdjustments));
        if (difference > 0.01m)
        {
            throw new ArgumentException($"Financial equation does not balance. ChargeAmount ({referenceAmount}) must equal AmountPaid ({dto.AmountPaid}) + Adjustments ({totalAdjustments}). Difference: {difference}");
        }

        if (await _repo.ActivePostExistsForLineAsync(dto.ClaimID, dto.ClaimLineID))
        {
            throw new InvalidOperationException("An active payment post already exists for this claim line. Void it before reposting.");
        }

        var adjustmentJson = JsonSerializer.Serialize(dto.Adjustments);
        var post = new PaymentPost
        {
            ClaimId = dto.ClaimID,
            ClaimLineId = dto.ClaimLineID,
            AmountPaid = dto.AmountPaid,
            AdjustmentJson = adjustmentJson,
            PostedDate = DateTime.UtcNow,
            PostedBy = currentUserID,
            Status = "Active"
        };

        post = await _repo.CreatePaymentPostAsync(post);

        var (newClaimStatus, totalPaid, totalCharge, denialCreated) = await RecalculateClaimStatusAsync(dto.ClaimID);
        var balance = await RecalculatePatientBalanceAsync(dto.ClaimID);

        await _repo.WriteAuditLogAsync(currentUserID, "POST_PAYMENT", $"PaymentPost:{post.PaymentId}",
            JsonSerializer.Serialize(new { claimID = dto.ClaimID, claimLineID = dto.ClaimLineID, amountPaid = dto.AmountPaid, totalAdjustments }));

        var createdPostDto = await MapPaymentPostDto(post);

        return new PostingResultDto
        {
            ClaimID = dto.ClaimID,
            PreviousClaimStatus = oldStatus,
            NewClaimStatus = newClaimStatus,
            TotalPaid = totalPaid,
            TotalCharge = totalCharge,
            TotalPatientResponsibility = balance.AmountDue,
            PatientBalance = balance,
            DenialCreated = denialCreated,
            CreatedPost = createdPostDto
        };
    }

    public async Task<ClaimPaymentSummaryDto> GetPaymentPostsByClaimAsync(int claimID)
    {
        var claim = await _repo.GetClaimByIdAsync(claimID);
        if (claim == null) throw new KeyNotFoundException("claim not found");

        var posts = await _repo.GetPaymentPostsByClaimAsync(claimID);
        var mapped = new List<PaymentPostDto>();

        decimal totalPaid = 0m;
        decimal totalCo = 0m;
        decimal totalPr = 0m;

        foreach (var p in posts)
        {
            var dto = await MapPaymentPostDto(p);
            mapped.Add(dto);

            if (string.Equals(p.Status, "Active", StringComparison.OrdinalIgnoreCase))
            {
                totalPaid += p.AmountPaid ?? 0m;
                totalCo += dto.Adjustments.Where(a => a.Group.Equals("CO", StringComparison.OrdinalIgnoreCase)).Sum(a => a.Amount);
                totalPr += dto.Adjustments.Where(a => a.Group.Equals("PR", StringComparison.OrdinalIgnoreCase)).Sum(a => a.Amount);
            }
        }

        return new ClaimPaymentSummaryDto
        {
            ClaimID = claimID,
            ClaimStatus = claim.ClaimStatus ?? string.Empty,
            TotalCharge = claim.TotalCharge ?? 0m,
            TotalPaid = totalPaid,
            TotalContractualAdjustment = totalCo,
            TotalPatientResponsibility = totalPr,
            PaymentPosts = mapped
        };
    }

    public async Task<PaymentPostDto> GetPaymentPostByIdAsync(int paymentID)
    {
        var post = await _repo.GetPaymentPostByIdAsync(paymentID);
        if (post == null) throw new KeyNotFoundException("payment not found");
        return await MapPaymentPostDto(post);
    }

    public async Task<PostingResultDto> VoidPaymentPostAsync(int paymentID, VoidPaymentPostRequestDto dto, int currentUserID)
    {
        var post = await _repo.GetPaymentPostByIdAsync(paymentID);
        if (post == null) throw new KeyNotFoundException("payment not found");

        if (string.Equals(post.Status, "Voided", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("Payment post is already voided");
        }

        post.Status = "Voided";
        await _repo.UpdatePaymentPostAsync(post);

        var claim = await _repo.GetClaimByIdAsync(post.ClaimId ?? 0);
        var oldStatus = claim?.ClaimStatus ?? string.Empty;

        var (newClaimStatus, totalPaid, totalCharge, denialCreated) = await RecalculateClaimStatusAsync(post.ClaimId ?? 0);
        var balance = await RecalculatePatientBalanceAsync(post.ClaimId ?? 0);

        await _repo.WriteAuditLogAsync(currentUserID, "VOID_PAYMENT", $"PaymentPost:{paymentID}",
            JsonSerializer.Serialize(new { claimID = post.ClaimId, claimLineID = post.ClaimLineId, amountPaid = post.AmountPaid ?? 0m, reason = dto.Reason }));

        return new PostingResultDto
        {
            ClaimID = post.ClaimId ?? 0,
            PreviousClaimStatus = oldStatus,
            NewClaimStatus = newClaimStatus,
            TotalPaid = totalPaid,
            TotalCharge = totalCharge,
            TotalPatientResponsibility = balance.AmountDue,
            PatientBalance = balance,
            DenialCreated = denialCreated,
            CreatedPost = await MapPaymentPostDto(post)
        };
    }

    public async Task<PatientBalanceListResponseDto> GetPatientBalancesAsync(PatientBalanceFilterParams filters)
    {
        filters.PageSize = Math.Min(filters.PageSize, 100);
        var (items, total) = await _repo.GetPatientBalancesPagedAsync(filters);
        var mapped = items.Select(MapBalance).ToList();
        return new PatientBalanceListResponseDto
        {
            TotalCount = total,
            TotalAmountDue = mapped.Sum(b => b.AmountDue),
            Balances = mapped
        };
    }

    public Task<AgingSummaryDto> GetAgingSummaryAsync()
    {
        return _repo.GetAgingSummaryAsync();
    }

    public async Task<PatientBalanceDto> GetPatientBalanceByIdAsync(int balanceID)
    {
        var b = await _repo.GetPatientBalanceByIdAsync(balanceID);
        if (b == null) throw new KeyNotFoundException("balance not found");
        return MapBalance(b);
    }

    public async Task<PatientBalanceListResponseDto> GetBalancesByPatientAsync(int patientID)
    {
        var patient = await _repo.GetPatientByIdAsync(patientID);
        if (patient == null) throw new KeyNotFoundException("patient not found");

        var items = await _repo.GetPatientBalancesByPatientAsync(patientID);
        var mapped = items.Select(MapBalance).ToList();
        return new PatientBalanceListResponseDto
        {
            TotalCount = mapped.Count,
            TotalAmountDue = mapped.Sum(b => b.AmountDue),
            Balances = mapped
        };
    }

    public async Task<PatientBalanceDto> UpdatePatientBalanceStatusAsync(int balanceID, UpdatePatientBalanceStatusRequestDto dto, int currentUserID)
    {
        var b = await _repo.GetPatientBalanceByIdAsync(balanceID);
        if (b == null) throw new KeyNotFoundException("balance not found");

        if (!string.Equals(dto.Status, "Paid", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(dto.Status, "WrittenOff", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("invalid status value");
        }

        var prev = b.Status;
        b.Status = dto.Status;
        if (string.Equals(dto.Status, "Paid", StringComparison.OrdinalIgnoreCase))
        {
            b.AmountDue = 0m;
        }

        await _repo.UpdatePatientBalanceAsync(b);

        await _repo.WriteAuditLogAsync(currentUserID, "UPDATE_BALANCE_STATUS", $"PatientBalance:{balanceID}",
            JsonSerializer.Serialize(new { previousStatus = prev, newStatus = dto.Status, reason = dto.Reason }));

        return MapBalance(b);
    }

    public async Task<AgingBatchJobResultDto> RunAgingBucketJobAsync(string? schedulerKey)
    {
        var configured = _config["SchedulerKey"];
        if (!string.IsNullOrWhiteSpace(configured) && !string.Equals(configured, schedulerKey))
        {
            throw new UnauthorizedAccessException("Invalid scheduler key");
        }

        var started = DateTime.UtcNow;
        var openBalances = await _repo.GetAllOpenBalancesAsync();
        int updated = 0;

        foreach (var b in openBalances)
        {
            if (b.ClaimId == null) continue;
            var firstPostDate = await _repo.GetFirstPostingDateForClaimAsync(b.ClaimId.Value) ?? started;
            var days = (DateTime.UtcNow - firstPostDate).Days;
            var newBucket = days <= 30 ? "0-30" :
                days <= 60 ? "31-60" :
                days <= 90 ? "61-90" : "90+";

            if (b.AgingBucket != newBucket)
            {
                b.AgingBucket = newBucket;
                updated++;
            }
        }

        await _repo.SaveAllPatientBalancesAsync(openBalances);

        await _repo.WriteAuditLogAsync(0, "AGING_BUCKET_JOB", "PatientBalance:batch",
            JsonSerializer.Serialize(new { balancesUpdated = updated, runAt = DateTime.UtcNow }));

        var completed = DateTime.UtcNow;
        return new AgingBatchJobResultDto
        {
            JobID = Guid.NewGuid().ToString("N"),
            RunAt = completed,
            BalancesUpdated = updated,
            DurationSeconds = (completed - started).TotalSeconds
        };
    }

    public async Task<StatementDto> GenerateStatementAsync(GenerateStatementRequestDto dto, int currentUserID)
    {
        var patient = await _repo.GetPatientByIdAsync(dto.PatientID);
        if (patient == null) throw new KeyNotFoundException("patient not found");
        if (dto.PeriodEnd < dto.PeriodStart) throw new ArgumentException("PeriodEnd must be after PeriodStart");

        var balances = (await _repo.GetPatientBalancesByPatientAsync(dto.PatientID))
            .Where(b => b.Status == "Open" && (b.AmountDue ?? 0m) > 0m)
            .ToList();

        if (balances.Count == 0) throw new ArgumentException("No open balances found for this patient");

        if (await _repo.StatementExistsForPeriodAsync(dto.PatientID, dto.PeriodStart, dto.PeriodEnd))
        {
            throw new InvalidOperationException("A statement already exists for this patient and period");
        }

        var lineItems = new List<StatementLineItemDto>();
        decimal totalBilled = 0m;
        decimal totalInsurancePaid = 0m;
        decimal totalPatientDue = 0m;

        foreach (var bal in balances)
        {
            var claim = await _repo.GetClaimByIdAsync(bal.ClaimId ?? 0);
            if (claim == null) continue;
            var enc = claim.EncounterId.HasValue ? await _repo.GetEncounterByIdAsync(claim.EncounterId.Value) : null;
            var serviceDate = enc == null ? DateOnly.FromDateTime(DateTime.UtcNow) : DateOnly.FromDateTime(enc.EncounterDateTime);

            var lines = await _repo.GetActiveClaimLinesByClaimAsync(claim.ClaimId);
            var posts = (await _repo.GetPaymentPostsByClaimAsync(claim.ClaimId)).Where(p => p.Status == "Active").ToList();

            foreach (var line in lines)
            {
                var post = posts.FirstOrDefault(p => p.ClaimLineId == line.ClaimLineId);
                if (post == null) continue;
                var adjustments = DeserializeAdjustments(post.AdjustmentJson);
                var coTotal = adjustments.Where(a => a.Group.Equals("CO", StringComparison.OrdinalIgnoreCase)).Sum(a => a.Amount);
                var prTotal = adjustments.Where(a => a.Group.Equals("PR", StringComparison.OrdinalIgnoreCase)).Sum(a => a.Amount);

                lineItems.Add(new StatementLineItemDto
                {
                    ClaimID = claim.ClaimId,
                    ServiceDate = serviceDate,
                    CptHcpcs = line.CptHcpcs ?? string.Empty,
                    Billed = line.ChargeAmount ?? 0m,
                    InsurancePaid = post.AmountPaid ?? 0m,
                    Adjustment = coTotal,
                    PatientDue = prTotal
                });

                totalBilled += line.ChargeAmount ?? 0m;
                totalInsurancePaid += post.AmountPaid ?? 0m;
                totalPatientDue += prTotal;
            }
        }

        var amountDue = balances.Sum(b => b.AmountDue ?? 0m);
        var summaryObj = new { lineItems, totalBilled, totalInsurancePaid, totalPatientDue };
        var summaryJson = JsonSerializer.Serialize(summaryObj);

        var statement = new Statement
        {
            PatientId = dto.PatientID,
            PeriodStart = dto.PeriodStart,
            PeriodEnd = dto.PeriodEnd,
            GeneratedDate = DateTime.UtcNow,
            AmountDue = amountDue,
            SummaryJson = summaryJson,
            Status = "Open"
        };

        statement = await _repo.CreateStatementAsync(statement);

        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        foreach (var bal in balances)
        {
            bal.LastStatementDate = today;
        }
        await _repo.SaveAllPatientBalancesAsync(balances);

        await _repo.WriteAuditLogAsync(currentUserID, "GENERATE_STATEMENT", $"Statement:{statement.StatementId}",
            JsonSerializer.Serialize(new { patientID = dto.PatientID, periodStart = dto.PeriodStart, periodEnd = dto.PeriodEnd, amountDue }));

        var frontDeskUsers = await _repo.GetUsersByRoleAsync("FrontDesk");
        foreach (var u in frontDeskUsers)
        {
            await _repo.CreateNotificationAsync(u.UserId,
                $"Statement generated for Patient #{dto.PatientID}: ${amountDue} due for period {dto.PeriodStart} to {dto.PeriodEnd}.",
                "Statement");
        }

        return MapStatement(statement, patient, lineItems);
    }

    public async Task<StatementBatchResultDto> GenerateStatementBatchAsync(GenerateStatementBatchRequestDto dto)
    {
        var configured = _config["SchedulerKey"];
        if (!string.IsNullOrWhiteSpace(configured) && !string.Equals(configured, dto.SchedulerKey))
        {
            throw new UnauthorizedAccessException("Invalid scheduler key");
        }

        var started = DateTime.UtcNow;
        int statementsGenerated = 0;
        int patientsProcessed = 0;
        decimal totalAmountBilled = 0m;

        var patientIds = await _repo.GetDistinctPatientIDsWithOpenBalancesAsync();
        foreach (var patientId in patientIds)
        {
            try
            {
                var result = await GenerateStatementAsync(new GenerateStatementRequestDto
                {
                    PatientID = patientId,
                    PeriodStart = dto.PeriodStart,
                    PeriodEnd = dto.PeriodEnd
                }, 0);

                statementsGenerated++;
                totalAmountBilled += result.AmountDue;
            }
            catch (InvalidOperationException)
            {
                // statement already exists - skip
            }
            catch (Exception ex)
            {
                await _repo.WriteAuditLogAsync(0, "GENERATE_STATEMENT_BATCH_ERROR", $"Patient:{patientId}", ex.Message);
            }

            patientsProcessed++;
        }

        var completed = DateTime.UtcNow;

        await _repo.WriteAuditLogAsync(0, "GENERATE_STATEMENT_BATCH", "Statement:batch",
            JsonSerializer.Serialize(new { statementsGenerated, patientsProcessed, totalAmountBilled }));

        var notifyUsers = (await _repo.GetUsersByRoleAsync("AR")).Concat(await _repo.GetUsersByRoleAsync("FrontDesk")).DistinctBy(u => u.UserId).ToList();
        foreach (var u in notifyUsers)
        {
            await _repo.CreateNotificationAsync(u.UserId,
                $"Statement batch complete: {statementsGenerated} statements generated for {patientsProcessed} patients. Total: ${totalAmountBilled}",
                "Statement");
        }

        return new StatementBatchResultDto
        {
            JobID = Guid.NewGuid().ToString("N"),
            StartedAt = started,
            CompletedAt = completed,
            StatementsGenerated = statementsGenerated,
            PatientsProcessed = patientsProcessed,
            TotalAmountBilled = totalAmountBilled,
            DurationSeconds = (completed - started).TotalSeconds
        };
    }

    public async Task<StatementListResponseDto> GetStatementsAsync(int? patientID, string? status, DateOnly? dateFrom, DateOnly? dateTo, int page, int pageSize)
    {
        pageSize = Math.Min(pageSize, 100);
        var (items, total) = await _repo.GetStatementsPagedAsync(patientID, status, dateFrom, dateTo, page, pageSize);
        return new StatementListResponseDto
        {
            TotalCount = total,
            Statements = items.Select(s =>
            {
                var patient = s.Patient;
                var lineItems = DeserializeStatementLineItems(s.SummaryJson);
                return MapStatement(s, patient, lineItems);
            }).ToList()
        };
    }

    public async Task<StatementDto> GetStatementByIdAsync(int statementID)
    {
        var s = await _repo.GetStatementByIdAsync(statementID);
        if (s == null) throw new KeyNotFoundException("statement not found");
        var lineItems = DeserializeStatementLineItems(s.SummaryJson);
        return MapStatement(s, s.Patient, lineItems);
    }

    public async Task<StatementDto> UpdateStatementStatusAsync(int statementID, UpdateStatementStatusRequestDto dto, int currentUserID)
    {
        var s = await _repo.GetStatementByIdAsync(statementID);
        if (s == null) throw new KeyNotFoundException("statement not found");
        s.Status = dto.Status;
        await _repo.UpdateStatementAsync(s);
        await _repo.WriteAuditLogAsync(currentUserID, "UPDATE_STATEMENT_STATUS", $"Statement:{statementID}",
            JsonSerializer.Serialize(new { newStatus = dto.Status }));
        return await GetStatementByIdAsync(statementID);
    }

    // ---- private helpers ----

    private async Task<(string newStatus, decimal totalPaid, decimal totalCharge, bool denialCreated)> RecalculateClaimStatusAsync(int claimID)
    {
        var claim = await _repo.GetClaimByIdAsync(claimID);
        if (claim == null) return (string.Empty, 0m, 0m, false);

        var lines = await _repo.GetActiveClaimLinesByClaimAsync(claimID);
        var posts = (await _repo.GetPaymentPostsByClaimAsync(claimID)).Where(p => p.Status == "Active").ToList();

        var totalPaid = posts.Sum(p => p.AmountPaid ?? 0m);
        var totalCharge = lines.Sum(l => l.ChargeAmount ?? 0m);

        bool hasDenialCo = posts.Any(p => DeserializeAdjustments(p.AdjustmentJson)
            .Any(a => a.Group.Equals("CO", StringComparison.OrdinalIgnoreCase) && DenialCarcCodes.Contains(a.Carc)));

        bool isDenial = totalPaid == 0m && hasDenialCo;
        var newStatus = isDenial ? "Denied" :
            totalPaid >= totalCharge && totalPaid > 0m ? "Paid" :
            totalPaid > 0m ? "PartiallyPaid" : "PartiallyPaid";

        await _repo.UpdateClaimStatusAsync(claimID, newStatus);

        bool denialCreated = false;
        if (isDenial)
        {
            denialCreated = await CreateDenialRecordsAsync(claimID, lines, posts);
        }

        return (newStatus, totalPaid, totalCharge, denialCreated);
    }

    private async Task<PatientBalanceDto> RecalculatePatientBalanceAsync(int claimID)
    {
        var claim = await _repo.GetClaimByIdAsync(claimID);
        if (claim == null) return new PatientBalanceDto();

        var posts = (await _repo.GetPaymentPostsByClaimAsync(claimID)).Where(p => p.Status == "Active").ToList();
        decimal totalPr = 0m;
        foreach (var p in posts)
        {
            var adjustments = DeserializeAdjustments(p.AdjustmentJson);
            totalPr += adjustments.Where(a => a.Group.Equals("PR", StringComparison.OrdinalIgnoreCase)).Sum(a => a.Amount);
        }

        var balance = await _repo.GetPatientBalanceByClaimAsync(claimID);
        if (balance != null)
        {
            balance.AmountDue = totalPr;
            balance.Status = totalPr == 0m ? "Paid" : "Open";
            await _repo.UpdatePatientBalanceAsync(balance);
        }
        else if (totalPr > 0m)
        {
            balance = new PatientBalance
            {
                PatientId = claim.PatientId,
                ClaimId = claimID,
                AmountDue = totalPr,
                AgingBucket = "0-30",
                LastStatementDate = null,
                Status = "Open"
            };
            balance = await _repo.CreatePatientBalanceAsync(balance);
        }
        else
        {
            balance = new PatientBalance
            {
                PatientId = claim.PatientId,
                ClaimId = claimID,
                AmountDue = 0m,
                AgingBucket = "0-30",
                Status = "Paid"
            };
        }

        var patient = claim.PatientId.HasValue ? await _repo.GetPatientByIdAsync(claim.PatientId.Value) : null;
        balance.Patient = patient;

        return MapBalance(balance);
    }

    private async Task<bool> CreateDenialRecordsAsync(int claimID, List<ClaimLine> lines, List<PaymentPost> posts)
    {
        var claim = await _repo.GetClaimByIdAsync(claimID);
        if (claim == null) return false;

        var reasonCodes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int denialCount = 0;

        foreach (var post in posts)
        {
            var adjustments = DeserializeAdjustments(post.AdjustmentJson);
            foreach (var adj in adjustments.Where(a => a.Group.Equals("CO", StringComparison.OrdinalIgnoreCase)))
            {
                var amountDenied = 0m;
                if (post.ClaimLineId.HasValue)
                {
                    var line = lines.FirstOrDefault(l => l.ClaimLineId == post.ClaimLineId.Value);
                    amountDenied = line?.ChargeAmount ?? 0m;
                }
                else
                {
                    amountDenied = claim.TotalCharge ?? 0m;
                }

                await _repo.CreateDenialAsync(new Denial
                {
                    ClaimId = claimID,
                    ClaimLineId = post.ClaimLineId,
                    ReasonCode = adj.Carc,
                    RemarkCode = null,
                    DenialDate = DateOnly.FromDateTime(DateTime.UtcNow),
                    AmountDenied = amountDenied,
                    Status = "Open"
                });

                reasonCodes.Add(adj.Carc);
                denialCount++;
            }
        }

        if (denialCount > 0)
        {
            var arUsers = await _repo.GetUsersByRoleAsync("AR");
            foreach (var u in arUsers)
            {
                await _repo.CreateNotificationAsync(u.UserId,
                    $"Claim #{claimID} has been denied (CARC {string.Join(",", reasonCodes)}). Please review and file an appeal if applicable.",
                    "Denial");
            }

            await _repo.WriteAuditLogAsync(0, "CREATE_DENIAL_FROM_POSTING", $"Claim:{claimID}",
                JsonSerializer.Serialize(new { denialCount, reasonCodes = reasonCodes.ToList() }));
        }

        return denialCount > 0;
    }

    private static bool IsValidRemitStatus(string status)
    {
        return status == "Loaded" || status == "Posted" || status == "Failed";
    }

    private static List<AdjustmentEntryDto> DeserializeAdjustments(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new List<AdjustmentEntryDto>();
        try
        {
            return JsonSerializer.Deserialize<List<AdjustmentEntryDto>>(json) ?? new List<AdjustmentEntryDto>();
        }
        catch
        {
            return new List<AdjustmentEntryDto>();
        }
    }

    private static List<StatementLineItemDto> DeserializeStatementLineItems(string? summaryJson)
    {
        if (string.IsNullOrWhiteSpace(summaryJson)) return new List<StatementLineItemDto>();
        try
        {
            using var doc = JsonDocument.Parse(summaryJson);
            if (!doc.RootElement.TryGetProperty("lineItems", out var items) || items.ValueKind != JsonValueKind.Array)
            {
                return new List<StatementLineItemDto>();
            }

            var list = new List<StatementLineItemDto>();
            foreach (var item in items.EnumerateArray())
            {
                list.Add(new StatementLineItemDto
                {
                    ClaimID = item.GetProperty("ClaimID").GetInt32(),
                    ServiceDate = DateOnly.Parse(item.GetProperty("ServiceDate").GetString() ?? DateTime.UtcNow.ToString("yyyy-MM-dd")),
                    CptHcpcs = item.GetProperty("CptHcpcs").GetString() ?? string.Empty,
                    Billed = item.GetProperty("Billed").GetDecimal(),
                    InsurancePaid = item.GetProperty("InsurancePaid").GetDecimal(),
                    Adjustment = item.GetProperty("Adjustment").GetDecimal(),
                    PatientDue = item.GetProperty("PatientDue").GetDecimal()
                });
            }
            return list;
        }
        catch
        {
            return new List<StatementLineItemDto>();
        }
    }

    private async Task<PaymentPostDto> MapPaymentPostDto(PaymentPost post)
    {
        var adjustments = DeserializeAdjustments(post.AdjustmentJson);
        var totalAdjusted = adjustments.Sum(a => a.Amount);
        var pr = adjustments.Where(a => a.Group.Equals("PR", StringComparison.OrdinalIgnoreCase)).Sum(a => a.Amount);

        int? lineNo = null;
        string? cpt = null;
        decimal chargeAmt = 0m;
        if (post.ClaimLineId.HasValue)
        {
            var line = await _repo.GetClaimLineByIdAsync(post.ClaimLineId.Value);
            lineNo = line?.LineNo;
            cpt = line?.CptHcpcs;
            chargeAmt = line?.ChargeAmount ?? 0m;
        }
        else
        {
            var claim = await _repo.GetClaimByIdAsync(post.ClaimId ?? 0);
            chargeAmt = claim?.TotalCharge ?? 0m;
        }

        var user = post.PostedBy.HasValue ? (await _repo.GetUsersByRoleAsync("AR")).FirstOrDefault(u => u.UserId == post.PostedBy.Value) : null;

        return new PaymentPostDto
        {
            PaymentID = post.PaymentId,
            ClaimID = post.ClaimId ?? 0,
            ClaimLineID = post.ClaimLineId,
            LineNo = lineNo,
            CptHcpcs = cpt,
            ChargeAmount = chargeAmt,
            AmountPaid = post.AmountPaid ?? 0m,
            Adjustments = adjustments,
            TotalAdjusted = totalAdjusted,
            PatientResponsibility = pr,
            PostedDate = post.PostedDate ?? DateTime.MinValue,
            PostedBy = post.PostedBy ?? 0,
            PostedByName = post.PostedByNavigation?.Name ?? user?.Name ?? string.Empty,
            Status = post.Status ?? string.Empty
        };
    }

    private static PatientBalanceDto MapBalance(PatientBalance b)
    {
        return new PatientBalanceDto
        {
            BalanceID = b.BalanceId,
            PatientID = b.PatientId ?? 0,
            PatientName = b.Patient?.Name ?? string.Empty,
            MRN = b.Patient?.Mrn ?? string.Empty,
            ClaimID = b.ClaimId ?? 0,
            AmountDue = b.AmountDue ?? 0m,
            AgingBucket = b.AgingBucket ?? string.Empty,
            LastStatementDate = b.LastStatementDate,
            Status = b.Status ?? string.Empty
        };
    }

    private static StatementDto MapStatement(Statement s, Patient? patient, List<StatementLineItemDto> items)
    {
        return new StatementDto
        {
            StatementID = s.StatementId,
            PatientID = s.PatientId ?? 0,
            PatientName = patient?.Name ?? string.Empty,
            MRN = patient?.Mrn ?? string.Empty,
            PeriodStart = s.PeriodStart ?? DateOnly.FromDateTime(DateTime.UtcNow),
            PeriodEnd = s.PeriodEnd ?? DateOnly.FromDateTime(DateTime.UtcNow),
            GeneratedDate = s.GeneratedDate ?? DateTime.MinValue,
            AmountDue = s.AmountDue ?? 0m,
            LineItems = items,
            Status = s.Status ?? string.Empty
        };
    }
}

