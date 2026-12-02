using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using FintechAutoSiteConfiguration.FunctionApp;
using FintechAutoSiteConfiguration.FunctionApp.Storage;

internal static class AutoSiteHostRegistration
{
    internal static IHostBuilder ConfigureAutoSite(this IHostBuilder host) => host
        .ConfigureAppConfiguration(configuration => configuration.AddEnvironmentVariables())
        .ConfigureServices((context, services) =>
        {
            services.AddOptions<ApplicationSettings>()
                .Bind(context.Configuration.GetSection("ApplicationSettings"))
                .Validate(settings => !string.IsNullOrWhiteSpace(settings.AzureSql),
                    "ApplicationSettings__AzureSql is required.")
                .Validate(settings => new[]
                {
                    settings.UnprocessedFolder, settings.ProcessedFolder, settings.ExceptionFolder,
                    settings.DuplicateFolder, settings.ConfigurationUpdateFolder, settings.DiscardedFolder
                }.All(path => !string.IsNullOrWhiteSpace(path) && path.StartsWith('/') &&
                    !path.Contains('\\') && !path.Split('/').Any(segment => segment is "." or "..") && path.Trim('/').Length > 0),
                    "All six ApplicationSettings folders must be absolute SFTP paths inside the CON container.")
                .ValidateOnStart();
    
            services.AddScoped<ParserService>();
            services.AddScoped<SQLService>();
            services.AddScoped<FileHelperService>();
            services.AddSingleton(_ => SftpConnectionSettings.Load(context.Configuration));
            services.AddScoped<IRemoteFiles, SftpRemoteFiles>();
            services.AddScoped<IConfigurationFiles, SftpConfigurationFiles>();
        });
}
