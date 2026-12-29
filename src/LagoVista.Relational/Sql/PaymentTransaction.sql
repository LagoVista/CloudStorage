-- Additive schema proposal for a separately approved, isolated DEV BillingDb.
-- Review against the existing BillingDb schema before applying; never run at host startup.
SET XACT_ABORT ON;
BEGIN TRANSACTION;
CREATE TABLE dbo.PaymentTransaction (
    Id uniqueidentifier NOT NULL PRIMARY KEY,
    OrganizationId nvarchar(32) NOT NULL,
    InvoiceId uniqueidentifier NOT NULL,
    CustomerId uniqueidentifier NOT NULL,
    SubscriptionId uniqueidentifier NULL,
    AccountId uniqueidentifier NOT NULL,
    PaymentProcessorId nvarchar(32) NOT NULL,
    MerchantReference nvarchar(128) NOT NULL,
    PaymentSourceReference nvarchar(256) NOT NULL,
    PaymentSourceType nvarchar(16) NOT NULL,
    TransactionType nvarchar(16) NOT NULL,
    OriginalTransactionId uniqueidentifier NULL,
    Amount decimal(19,4) NOT NULL,
    Currency nvarchar(3) NOT NULL,
    RequestedById nvarchar(32) NOT NULL,
    RequestedByApp nvarchar(64) NOT NULL,
    RequestedUtc datetime2 NOT NULL,
    IsSimulated bit NOT NULL,
    Status nvarchar(24) NOT NULL,
    Version bigint NOT NULL,
    UpdatedUtc datetime2 NOT NULL,
    ProviderTransactionId nvarchar(128) NULL,
    OutcomeCode nvarchar(64) NULL
);
CREATE INDEX IX_PaymentTransaction_OrganizationId_InvoiceId ON dbo.PaymentTransaction(OrganizationId, InvoiceId);
CREATE INDEX IX_PaymentTransaction_OriginalTransactionId ON dbo.PaymentTransaction(OriginalTransactionId);
CREATE TABLE dbo.PaymentTransactionJournal (
    TransactionId uniqueidentifier NOT NULL,
    Sequence bigint NOT NULL,
    TimestampUtc datetime2 NOT NULL,
    Status nvarchar(24) NOT NULL,
    EventCode nvarchar(64) NOT NULL,
    ProviderTransactionId nvarchar(128) NULL,
    IsSimulated bit NOT NULL,
    CONSTRAINT PK_PaymentTransactionJournal PRIMARY KEY(TransactionId, Sequence),
    CONSTRAINT FK_PaymentTransactionJournal_PaymentTransaction FOREIGN KEY(TransactionId)
        REFERENCES dbo.PaymentTransaction(Id)
);
COMMIT TRANSACTION;
