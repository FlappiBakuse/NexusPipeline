import { afterEach, expect, test } from 'vitest';
import { locale } from '../../apps/web/src/app/locale';
import { planNextStep, planReason } from '../../apps/web/src/pages/execution-plan';

// ExecutionSelectionPolicy and ExecutionPlanBuilder emit selection, group and readiness reasons.
const reasonCodes = [
  'execution_inputs_verified',
  'execution_capture_runtime_unbound',
  'execution_binding_disabled',
  'execution_run_days_exhausted',
  'execution_daily_success_limit',
  'execution_extension_disabled',
  'configuration_original_lost',
  'configuration_recovery_pending',
  'execution_queue_dependency_not_successful',
  'execution_no_enabled_bindings',
  'execution_script_missing',
  'execution_queue_missing',
  'execution_no_runnable_targets',
  'configuration_required',
  'configuration_access_denied',
  'execution_queue_empty',
  'execution_binding_missing',
  'execution_user_missing',
  'execution_inputs_required',
  'execution_has_runnable_items',
  'execution_group_partial',
  'execution_extension_provider_unavailable',
  'execution_configuration_resource_limit',
  'execution_mumu_discovery_required',
  'execution_provider_configuration_unavailable',
  'execution_input_unavailable',
  'execution_journal_capacity_exceeded',
  'automation_queue_mixed_run_modes',
  'configuration_owner_changed',
  'configuration_adapter_owner_unbound',
  'configuration_provider_owner_unbound',
  'configuration_generic_definition_unbound',
  'configuration_adapter_resource_unbound',
  'configuration_adapter_source_missing',
  'configuration_run_task_resource_missing',
  'configuration_provider_declaration_coverage',
  'configuration_generic_path_invalid',
  'configuration_document_empty',
  'configuration_document_invalid',
  'configuration_span_invalid',
  'configuration_document_duplicate_key',
  'configuration_yaml_reference_unsupported',
  'configuration_yaml_key_unsupported',
  'configuration_number_invalid',
  'configuration_resource_opaque',
  'configuration_document_limit',
  'configuration_document_node_limit',
  'configuration_scalar_limit',
  'configuration_read_set_limit',
  'configuration_selector_not_found',
  'configuration_selector_ambiguous',
  'configuration_patch_absence_invalid',
  'configuration_patch_expected_mismatch',
  'configuration_address_invalid',
  'configuration_contract_invalid',
  'configuration_instance_selection_required',
  'configuration_source_changed',
  'configuration_revision_conflict'
];

afterEach(() => { locale.value = 'zh-CN'; });

test.each(reasonCodes)('localizes the execution plan reason %s', code => {
  const messages = (['zh-CN', 'en-US'] as const).map(language => {
    locale.value = language;
    const reason = planReason(code);
    expect(reason.trim()).not.toBe('');
    expect(reason).not.toBe(planReason('unrecognized_plan_reason'));
    expect(reason).not.toMatch(/\b[a-z0-9]+(?:_[a-z0-9]+)+\b/i);
    expect(planNextStep(code)).not.toMatch(/\b[a-z0-9]+(?:_[a-z0-9]+)+\b/i);
    return reason;
  });
  expect(messages[0]).toMatch(/\p{Script=Han}/u);
  expect(messages[1]).not.toMatch(/\p{Script=Han}/u);
});

test.each(['zh-CN', 'en-US'] as const)('keeps unrecognized diagnostic codes out of the %s plan', language => {
  locale.value = language;
  expect(planReason('unrecognized_plan_reason')).not.toMatch(/\b[a-z0-9]+(?:_[a-z0-9]+)+\b/i);
});
