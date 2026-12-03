using Microsoft.AspNetCore.Authentication.Negotiate;
using Microsoft.EntityFrameworkCore;
using Valuer_Verification_System.Data;
using Valuer_Verification_System.Domain.Dates;
using Valuer_Verification_System.Domain.WeekWindows;
using Valuer_Verification_System.Infrastructure.Configuration;
using Valuer_Verification_System.Infrastructure.Configuration.Email;
using Valuer_Verification_System.Infrastructure.Configuration.Filters;
using Valuer_Verification_System.Infrastructure.Storage;
using Valuer_Verification_System.Services.Home;
using Valuer_Verification_System.Services.Manager;
using Valuer_Verification_System.Services.Notice;
using Valuer_Verification_System.Services.Notifications;
using Valuer_Verification_System.Services.Permissions;
using Valuer_Verification_System.Services.Qa;
using Valuer_Verification_System.Services.Roll;
using Valuer_Verification_System.Services.Stats;
using Valuer_Verification_System.Services.Upload;
using Valuer_Verification_System.Services.Valuer;
using Valuer_Verification_System.Services.Verifications;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddDbContext<VvsDbContext>(options =>
    options.UseSqlServer(builder.Configuration.GetConnectionString("DefaultConnection")));

// Add services to the container.
builder.Services.AddControllersWithViews();

builder.Services.AddScoped<AppUserContextFilter>();

builder.Services.AddControllersWithViews(options =>
{
    options.Filters.Add<AppUserContextFilter>();
});

//-----------------Email--------------------------------------
builder.Services.Configure<EmailSettings>(builder.Configuration.GetSection("Email"));

builder.Services.AddScoped<IEmailService,EmailService>();

//----------------------------------------Storage---------------------------------------
builder.Services.Configure<StorageSettings>(builder.Configuration.GetSection("Storage"));

builder.Services.AddSingleton<IStorageService,StorageService>();

//-------------------------Date Configurations-------------------------------------
builder.Services.Configure<HolidaySettings>(builder.Configuration.GetSection("Holidays"));

builder.Services.AddScoped<IWeekWindowCalculator,WeekWindowCalculator>();

builder.Services.AddScoped<IWeekWindowService,WeekWindowService>();

//-------------------------------Upload---------------------------------------

builder.Services.AddScoped<IExtractUploadService,ExtractUploadService>();

builder.Services.AddScoped<IValuerUsernameResolver,ValuerUsernameResolver>();

builder.Services.AddScoped<IExtractFolderImportService,ExtractFolderImportService>();

builder.Services.AddHostedService<ExtractFolderHostedService>();

builder.Services.Configure<ExtractInboxSettings>(builder.Configuration.GetSection("ExtractInbox"));
// One root folder: if ExtractInbox:FolderPath is not set, the inbox is {Storage:RootPath}\{Storage:ExtractsFolder}.
builder.Services.PostConfigure<ExtractInboxSettings>(o =>
{
    if (string.IsNullOrWhiteSpace(o.FolderPath))
    {
        var root = builder.Configuration["Storage:RootPath"] ?? "";
        var sub = builder.Configuration["Storage:ExtractsFolder"] ?? "ExtractInbox";
        if (!string.IsNullOrWhiteSpace(root)) o.FolderPath = Path.Combine(root, sub);
    }
});

builder.Services.AddSingleton<IExtractFolderImportLock, ExtractFolderImportLock>();
//------------------------------------------Valuer Inbox---------------------------------
builder.Services.AddScoped<IValuerVerificationService,ValuerVerificationService>();

builder.Services.AddScoped<IValuerDashboardService,ValuerDashboardService>();

builder.Services.AddScoped<IValuerRowDetailsService,ValuerRowDetailsService>();
builder.Services.AddHttpClient<INoticeRunService, NoticeRunService>()
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
    {
        // Development only: eNotice runs on a local https development certificate.
        ServerCertificateCustomValidationCallback = (msg, cert, chain, errors) =>
            errors == System.Net.Security.SslPolicyErrors.None
            || (builder.Environment.IsDevelopment() && msg.RequestUri?.IsLoopback == true)
    });

//-------------------------------Manager Reassignment---------------------------------
builder.Services.AddScoped<IManagerReassignmentService, ManagerReassignmentService>();
builder.Services.AddScoped<IQaService, QaService>();

builder.Services.AddScoped<IManagerDashboardService,ManagerDashboardService>();
builder.Services.AddScoped<IManagerWeekViewService, ManagerWeekViewService>();
builder.Services.AddScoped<IWeekRowStore, WeekRowStore>();

builder.Services.Configure<RollVerificationSettings>(builder.Configuration.GetSection(RollVerificationSettings.SectionName));
builder.Services.AddScoped<IRollVerificationService, RollVerificationService>();

//---------------------------------Notice ---------------------------------
builder.Services.AddScoped<INoticeGuardService,NoticeGuardService>();


builder.Services.AddScoped<INoticePdfService, NoticePdfService>();

builder.Services.AddScoped<INoticePrintService, NoticePrintService>();

builder.Services.AddScoped<INoticeSendService, NoticeSendService>();

builder.Services.AddScoped<INoticeQaService,NoticeQaService>();

builder.Services.AddScoped<INoticeCleaningService, NoticeCleaningService>();
builder.Services.AddScoped<ITownshipAllocationService, TownshipAllocationService>();
builder.Services.AddSingleton<Valuer_Verification_System.Services.Permissions.IUserDirectory, Valuer_Verification_System.Services.Permissions.UserDirectory>();
builder.Services.AddScoped<Microsoft.AspNetCore.Authentication.IClaimsTransformation, Valuer_Verification_System.Services.Permissions.FullNameClaimsTransformation>();
builder.Services.AddScoped<IDataQaService, DataQaService>();
builder.Services.AddScoped<IWeekTableSummaryService, WeekTableSummaryService>();
builder.Services.Configure<Valuer_Verification_System.Infrastructure.Configuration.AppModeSettings>(
    builder.Configuration.GetSection(Valuer_Verification_System.Infrastructure.Configuration.AppModeSettings.SectionName));
builder.Services.AddSingleton<Valuer_Verification_System.Infrastructure.Configuration.IAppMode,
    Valuer_Verification_System.Infrastructure.Configuration.AppMode>();

builder.Services.AddScoped<ILatestCleaningTableResolver,LatestCleaningTableResolver>();

builder.Services.AddScoped<IExtractApprovalNotificationService,ExtractApprovalNotificationService>();

builder.Services.AddScoped<IExtractCleaningService, ExtractCleaningService>();
//---------------------------------Stats ---------------------------------
builder.Services.AddScoped<ISection78StatsService,Section78StatsService>();

builder.Services.AddScoped<IStatsExportService,StatsExportService>();

//------------------------------Home--------------------------------------------

builder.Services.AddScoped<IDataTeamDashboardService,DataTeamDashboardService>();

builder.Services.AddScoped<IValuerBulkVerificationService, ValuerBulkVerificationService>();

//----------------------------Notifications--------------------------------
builder.Services.AddScoped<INotificationService,NotificationService>();

builder.Services.AddScoped<INotificationReminderJob,NotificationReminderJob>();
builder.Services.Configure<Valuer_Verification_System.Infrastructure.Configuration.ReminderSettings>(
    builder.Configuration.GetSection(Valuer_Verification_System.Infrastructure.Configuration.ReminderSettings.SectionName));

builder.Services.AddHostedService<NotificationHostedService>();

// ── NEW: IHttpContextAccessor (required by UserService) ───────────────────────
builder.Services.AddHttpContextAccessor();



// ── NEW: User + Permission services ──────────────────────────────────────────
builder.Services.AddScoped<IUserService, UserService>();
builder.Services.AddSingleton<IPermissionService, PermissionService>();

// ✅ Bind RolePermissions from appsettings.json
builder.Services.Configure<RolePermissionsOptions>(
    builder.Configuration.GetSection(RolePermissionsOptions.SectionName));

builder.Services.AddAuthentication(NegotiateDefaults.AuthenticationScheme)
   .AddNegotiate();

builder.Services.AddAuthorization(options =>
{
    // By default, all incoming requests will be authorized according to the default policy.
    options.FallbackPolicy = options.DefaultPolicy;
});
builder.Services.AddRazorPages();

var app = builder.Build();

// Configure the HTTP request pipeline.
if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Home/Error");
    // The default HSTS value is 30 days. You may want to change this for production scenarios, see https://aka.ms/aspnetcore-hsts.
    app.UseHsts();
}

app.UseHttpsRedirection();
app.UseRouting();


app.UseAuthentication();
app.UseAuthorization();

app.MapStaticAssets();

app.MapControllerRoute(
    name: "default",
    pattern: "{controller=Home}/{action=Index}/{id?}")
    .WithStaticAssets();


app.Run();