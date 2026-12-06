using Microsoft.Extensions.DependencyInjection;
using RxSuite.Application.Abstractions;
using RxSuite.Infrastructure.Messaging;
using RxSuite.Infrastructure.Persistence.Connection;
using RxSuite.Infrastructure.Persistence.Repositories;
using RxSuite.Infrastructure.Services;

namespace RxSuite.Infrastructure;

/// <summary>
/// Registers the Infrastructure layer: binds each Application interface to its implementation.
/// All implementation classes are internal, so nothing outside this project can depend on them.
/// </summary>
public static class DependencyInjection
{
    public static IServiceCollection AddInfrastructure(this IServiceCollection services, string connectionString,
        PrescriptionImageOptions? prescriptionImages = null, MessagingOptions? messaging = null)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
            throw new ArgumentException("The database connection string is missing.", nameof(connectionString));

        AddPersistence(services, connectionString);
        AddServices(services, prescriptionImages ?? new PrescriptionImageOptions());
        AddMessaging(services, messaging ?? new MessagingOptions());
        return services;
    }

    #region Persistence

    private static void AddPersistence(IServiceCollection services, string connectionString)
    {
        DateOnlyHandler.Register();
        services.AddSingleton<IDbConnectionFactory>(new SqlConnectionFactory(connectionString));

        // ONE DbSession per request, seen through two interfaces: repositories use IDbSession,
        // the pipeline uses IUnitOfWork. Same object, so all repositories share one transaction.
        services.AddScoped<DbSession>();
        services.AddScoped<IDbSession>(provider => provider.GetRequiredService<DbSession>());
        services.AddScoped<IUnitOfWork>(provider => provider.GetRequiredService<DbSession>());

        services.AddScoped<IPlatformRepository, PlatformRepository>();
        services.AddScoped<IUserRepository, UserRepository>();
        services.AddScoped<IAuditRepository, AuditRepository>();
        services.AddScoped<IItemRepository, ItemRepository>();
        services.AddScoped<IStockRepository, StockRepository>();
        services.AddScoped<ISupplierRepository, SupplierRepository>();
        services.AddScoped<IPurchaseOrderRepository, PurchaseOrderRepository>();
        services.AddScoped<IGoodsReceiptRepository, GoodsReceiptRepository>();
        services.AddScoped<IShiftRepository, ShiftRepository>();
        services.AddScoped<ISaleRepository, SaleRepository>();
        services.AddScoped<IEtaDocumentRepository, EtaDocumentRepository>();
        services.AddScoped<IDrugRepository, DrugRepository>();
        services.AddScoped<IPatientRepository, PatientRepository>();
        services.AddScoped<IPrescriberRepository, PrescriberRepository>();
        services.AddScoped<IPrescriptionRepository, PrescriptionRepository>();
        services.AddScoped<IDispenseRepository, DispenseRepository>();
        services.AddScoped<IControlledRegisterRepository, ControlledRegisterRepository>();
        services.AddScoped<ITransferRepository, TransferRepository>();
        services.AddScoped<IBranchItemSettingRepository, BranchItemSettingRepository>();
        services.AddScoped<IBranchReportRepository, BranchReportRepository>();
        services.AddScoped<IInsuranceRepository, InsuranceRepository>();
        services.AddScoped<IClaimRepository, ClaimRepository>();
        services.AddScoped<ICustomerRepository, CustomerRepository>();
        services.AddScoped<ILoyaltyRepository, LoyaltyRepository>();
        services.AddScoped<ICreditRepository, CreditRepository>();
        services.AddScoped<IMessagingRepository, MessagingRepository>();
        services.AddScoped<IDeliveryZoneRepository, DeliveryZoneRepository>();
        services.AddScoped<IOnlineOrderRepository, OnlineOrderRepository>();
        services.AddScoped<IHospitalRepository, HospitalRepository>();
        services.AddScoped<IReportRepository, ReportRepository>();
        services.AddScoped<IReportScheduleRepository, ReportScheduleRepository>();
        services.AddScoped<IForecastRepository, ForecastRepository>();
        services.AddScoped<INotificationRepository, NotificationRepository>();
        services.AddScoped<IIntegrationRepository, IntegrationRepository>();
        services.AddScoped<IApiClientRepository, ApiClientRepository>();
        services.AddScoped<IWebhookRepository, WebhookRepository>();
        services.AddScoped<IPublicApiRepository, PublicApiRepository>();
        services.AddScoped<IImportRepository, ImportRepository>();
        services.AddDataProtection();
        services.AddSingleton<ISecretProtector, SecretProtector>();
        services.AddSingleton<IWebhookSender, WebhookSender>();
        services.AddSingleton<IImportFileReader, ImportFileReader>();
        services.AddSingleton<IReportFileWriter, ReportFileWriter>();
    }

    #endregion

    #region Services

    private static void AddServices(IServiceCollection services, PrescriptionImageOptions prescriptionImages)
    {
        services.AddSingleton<IClock, SystemClock>();
        services.AddSingleton<ISecretHasher, SecretHasher>();
        services.AddSingleton<IEtaGateway, UnconfiguredEtaGateway>();
        services.AddSingleton<IInsuranceEligibilityGateway, UnconfiguredInsuranceEligibilityGateway>();
        services.AddSingleton<IOnlinePaymentGateway, UnconfiguredOnlinePaymentGateway>();
        services.AddSingleton<IPrescriptionImageStore>(new EncryptedFilePrescriptionImageStore(prescriptionImages));
    }

    #endregion

    #region Messaging (INT-02, INT-03)

    /// <summary>
    /// WhatsApp (Meta Cloud API) and SMS (SMS Misr). Scoped like the repositories they read each pharmacy's
    /// accounts from; the HTTP clients come from the factory, with a short timeout so one slow provider
    /// cannot hold up the queue.
    /// </summary>
    private static void AddMessaging(IServiceCollection services, MessagingOptions options)
    {
        services.AddSingleton(options);
        services.AddHttpClient<WhatsAppCloudClient>(http => http.Timeout = TimeSpan.FromSeconds(15));
        services.AddHttpClient<SmsMisrClient>(http => http.Timeout = TimeSpan.FromSeconds(15));
        services.AddScoped<MessagingAccounts>();
        services.AddScoped<IMessageGateway, ProviderMessageGateway>();
        services.AddScoped<IWhatsAppMediaDownloader, WhatsAppMediaDownloader>();
    }

    #endregion
}
