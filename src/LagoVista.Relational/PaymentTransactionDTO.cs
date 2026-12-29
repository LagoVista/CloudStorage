using Microsoft.EntityFrameworkCore;
using System;
using System.Collections.Generic;

namespace LagoVista.Relational
{
    // Authorized application instruction. The payment appliance only changes execution fields.
    // A payment transaction is not a payroll Payment or an accounting AccountTransaction.
    public class PaymentTransactionDTO
    {
        public Guid Id { get; set; }
        public string OrganizationId { get; set; }
        public Guid InvoiceId { get; set; }
        public Guid CustomerId { get; set; }
        public Guid? SubscriptionId { get; set; }
        public Guid AccountId { get; set; }
        public string PaymentProcessorId { get; set; }
        public string MerchantReference { get; set; }
        public string PaymentSourceReference { get; set; }
        public string PaymentSourceType { get; set; }
        public string TransactionType { get; set; }
        public Guid? OriginalTransactionId { get; set; }
        public decimal Amount { get; set; }
        public string Currency { get; set; }
        public string RequestedById { get; set; }
        public string RequestedByApp { get; set; }
        public DateTime RequestedUtc { get; set; }
        public bool IsSimulated { get; set; }

        public string Status { get; set; }
        public long Version { get; set; }
        public DateTime UpdatedUtc { get; set; }
        public string ProviderTransactionId { get; set; }
        public string OutcomeCode { get; set; }

        public List<PaymentTransactionJournalDTO> Journal { get; set; } = new();

        public static void Configure(ModelBuilder modelBuilder)
        {
            var entity = modelBuilder.Entity<PaymentTransactionDTO>();
            entity.ToTable("PaymentTransaction", "dbo");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).ValueGeneratedNever();
            entity.Property(x => x.OrganizationId).HasMaxLength(32).IsRequired();
            entity.Property(x => x.PaymentProcessorId).HasMaxLength(32).IsRequired();
            entity.Property(x => x.MerchantReference).HasMaxLength(128).IsRequired();
            entity.Property(x => x.PaymentSourceReference).HasMaxLength(256).IsRequired();
            entity.Property(x => x.PaymentSourceType).HasMaxLength(16).IsRequired();
            entity.Property(x => x.TransactionType).HasMaxLength(16).IsRequired();
            entity.Property(x => x.Currency).HasMaxLength(3).IsRequired();
            entity.Property(x => x.Amount).HasPrecision(19, 4);
            entity.Property(x => x.RequestedById).HasMaxLength(32).IsRequired();
            entity.Property(x => x.RequestedByApp).HasMaxLength(64).IsRequired();
            entity.Property(x => x.Status).HasMaxLength(24).IsRequired();
            entity.Property(x => x.ProviderTransactionId).HasMaxLength(128).IsRequired(false);
            entity.Property(x => x.OutcomeCode).HasMaxLength(64).IsRequired(false);
            entity.Property(x => x.Version).IsConcurrencyToken();
            entity.HasIndex(x => new { x.OrganizationId, x.InvoiceId });
            entity.HasIndex(x => x.OriginalTransactionId);
            entity.HasMany(x => x.Journal).WithOne().HasForeignKey(x => x.TransactionId)
                .OnDelete(DeleteBehavior.Restrict);
        }
    }

    public class PaymentTransactionJournalDTO
    {
        public Guid TransactionId { get; set; }
        public long Sequence { get; set; }
        public DateTime TimestampUtc { get; set; }
        public string Status { get; set; }
        public string EventCode { get; set; }
        public string ProviderTransactionId { get; set; }
        public bool IsSimulated { get; set; }

        public static void Configure(ModelBuilder modelBuilder)
        {
            var entity = modelBuilder.Entity<PaymentTransactionJournalDTO>();
            entity.ToTable("PaymentTransactionJournal", "dbo");
            entity.HasKey(x => new { x.TransactionId, x.Sequence });
            entity.Property(x => x.Status).HasMaxLength(24).IsRequired();
            entity.Property(x => x.EventCode).HasMaxLength(64).IsRequired();
            entity.Property(x => x.ProviderTransactionId).HasMaxLength(128).IsRequired(false);
        }
    }
}
