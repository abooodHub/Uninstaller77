export const hostOperations = [
  'getState', 'navigate', 'refresh', 'search', 'sort', 'category',
  'saveInventoryBaseline', 'compareInventoryBaseline', 'saveAppGroup', 'applyAppGroup', 'deleteAppGroup',
  'scanPortableFolder', 'reviewPortableCandidate', 'exportWingetList', 'readWingetList', 'installWingetPackage',
  'pickWindowTarget', 'reviewProgramFile', 'closeUnregistered', 'confirmUnregistered', 'retryUnregisteredDelete', 'reviewPendingDeletion',
  'startInstallationRecording', 'finishInstallationRecording', 'cancelInstallationRecording', 'exportInstallationRecording',
  'scanSoftwareHealth', 'chooseSoftwareHealthFolder', 'cancelSoftwareHealth', 'reviewBrokenRegistration',
  'selectAll', 'selectApp', 'openDetails', 'closeDetails', 'promptUninstall',
  'cancelConfirm', 'setUninstallOptions', 'confirmUninstall', 'cancelProgress',
  'closeProgress', 'stopBatch', 'resolveRestore', 'openHistoryLog', 'searchHistory', 'exportHistory', 'runBatch', 'openResidualReview', 'selectResidual', 'selectAllResiduals',
  'deselectAllResiduals', 'deselectBulkResiduals', 'selectResidualGroup', 'skipResiduals', 'cancelHistoryScan', 'stopResidualCleanup', 'deleteReviewedResiduals', 'restoreQuarantine',
  'setLanguage', 'setReduceMotion', 'setQueueProtection', 'setUninstallTimeout', 'openSystemRestore', 'loadHistory', 'changeHistoryPage', 'setShowTestRecords',
  'openHistoryDetails', 'closeHistoryDetails', 'rescanHistoryResiduals', 'clearHistory', 'openSettings', 'closeSettings', 'openProductWebsite',
  'scanExtensions', 'openExtensionManager', 'scanStartupApps', 'setStartupEnabled', 'setStartupBatchEnabled', 'openStartupSettings', 'exportApps',
  'upgradePackage', 'checkPackageUpdates', 'cancelPackageUpdates', 'refreshControlCenter', 'openControlFolder', 'openWindowsAppsSettings', 'exportSupportReport',
  'retryQueueVerification', 'reviewQueue', 'openQueueReview', 'acknowledgeQueueReview', 'openAppxLog', 'inventoryRendered', 'performanceMark'
] as const

export type HostOperation = typeof hostOperations[number]
export type HostAction = (operation: HostOperation, payload?: Record<string, unknown>) => Promise<boolean>
