import type { AutomationBundle, AutomationBindingPolicyOverrides } from './wire.generated';

export function newScriptDraft(): AutomationBundle['scripts'][number] {
  return {
    id: '', name: '', kind: 'generic', rootId: '',
    executable: { rootId: '', relative: '' },
    arguments: [], configurationPaths: [], logPaths: [],
    limits: { maximumAttempts: 1, stallTimeoutSeconds: 0, totalTimeoutSeconds: 0 },
    judgement: { successKeywords: [], failureKeywords: [], language: 'keywords' },
    updateConfigurationAtFinish: false,
    adapterResources: []
  };
}

export function newUserDraft(): AutomationBundle['users'][number] {
  return { id: '', name: '', order: 0 };
}

export function newQueueDraft(): AutomationBundle['queues'][number] {
  return { id: '', name: '', scriptIds: [], completionAction: 'none', notifyEnabled: false, notificationTaskIds: [], order: 0 };
}

export function newBindingOverrides(): AutomationBindingPolicyOverrides {
  return {
    general: { syncEnabled: false, enabled: false, runDays: -1, maximumSuccessfulRunsPerDay: -1 },
    notification: { syncEnabled: false, notifyEnabled: false, notificationTaskIds: [] },
    advanced: { syncEnabled: false, preOnceAfterSuccess: false, postFinalOnly: false }
  };
}
