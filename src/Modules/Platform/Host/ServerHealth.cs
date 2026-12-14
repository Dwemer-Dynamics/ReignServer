using System.Collections.Generic;
using System.Reflection;

namespace ReignServer
{
    internal static partial class Program
    {
        private static readonly string ServerBuild = typeof(Program).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? typeof(Program).Assembly.GetName().Version.ToString();

        // Report readiness without opening a campaign or running its migrations.
        internal static Dictionary<string, object> ServerHealth()
        {
            return new Dictionary<string, object>
            {
                ["ok"] = true,
                ["dialoguePreviewVersion"] = 1,
                ["migrationPreviewVersion"] = 1,
                ["activeInteractiveRequests"] = System.Threading.Volatile.Read(ref InteractiveRequests.InteractiveRequestCount),
                ["serverBuild"] = ServerBuild,
                ["service"] = "BannerlordReignServer",
                ["databaseName"] = ReignPostgreSqlOptions.FromEnvironment().Database,
                ["databaseSchemaVersion"] = ReignPostgreSqlStorage.DatabaseSchemaVersion,
                ["requiredDatabaseSchemaVersion"] = ReignPostgreSqlStorage.RequiredDatabaseSchemaVersion,
                ["databaseSchemaUpToDate"] = ReignPostgreSqlStorage.DatabaseSchemaVersion == ReignPostgreSqlStorage.RequiredDatabaseSchemaVersion,
                ["requiredCampaignMigrationVersion"] = PersistenceService.LatestCampaignMigrationVersion,
                ["characterEditorNativeOwnershipEnabled"] = CharactersService.OwnedAutomaticNotableDeliveryReady,
                ["protocolVersion"] = Reign.Core.Contracts.Platform.ReignInstallation.SupportedProtocol,
                ["serverVersion"] = Reign.Core.Contracts.Platform.ReignInstallation.TryLoadCurrent()?.Version ?? typeof(Program).Assembly.GetName().Version.ToString(3),
                ["contentVersion"] = Reign.Core.Contracts.Platform.ReignInstallation.TryLoadCurrent()?.ContentVersion ?? "development",
                ["dataDir"] = DataDir,
                ["processId"] = System.Environment.ProcessId,
                ["port"] = ActiveServerPort,
                ["managedBy"] = "ReignServer",
                [Reign.Core.Contracts.Actions.ReignRulerRecruitment.Capability] = Reign.Core.Contracts.Actions.ReignRulerRecruitment.Schema,
                // Exact additive capability: the route, preflight and legacy guards are wired.
                [Reign.Core.Contracts.Actions.TerminalActionReportProtocol.HealthCapabilityField] =
                    Reign.Core.Contracts.Actions.TerminalActionReportProtocol.RequestSchema,
                // Additive: verified-load recovery, load proofs and admission-bound acks are wired.
                [Reign.Core.Contracts.Actions.TerminalActionReportProtocol.RecoveryHealthCapabilityField] =
                    Reign.Core.Contracts.Actions.TerminalActionReportProtocol.RecoverySchema
            };
        }
    }
}
