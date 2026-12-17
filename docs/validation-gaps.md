# Validation methods and gaps

This editable ledger lists how each active requirement is checked. Add at
least one row for **every active requirement** in `docs/Requirements/`,
including requirements with automated tests. This file is yours to edit;
bundle updates do not overwrite it.

The ledger describes validation methods. It does not record that a test ran
or passed. Use test-run reports and the evidence matrix to review actual
outcomes. Follow the [installed Governance policy](../governance.md).

| Requirement | Validation method | Evidence or procedure | Owner | Validation targets | Prerequisites | Gap or waiver details |
| --- | --- | --- | --- | --- | --- | --- |
| FEAT-21-001 | portable automated | `StorageTestEnvironmentTests.Only_the_full_initial_namespace_mapping_uses_root_storage_metadata` | Mauve.Storage maintainers |  | .NET 11 |  |
| FEAT-21-002 | portable automated | `BlobStoreTests.A_cancelled_ingest_leaves_no_temporary_file_and_publishes_nothing` | Mauve.Storage maintainers |  | .NET 11 |  |
| FEAT-21-002 | portable automated | `BlobStoreTests.Concurrent_ingests_of_one_digest_from_separate_store_instances_publish_one_blob` | Mauve.Storage maintainers |  | .NET 11 |  |
| FEAT-21-002 | portable automated | `BlobStoreTests.Ingest_rejects_a_digest_mismatch_without_publishing` | Mauve.Storage maintainers |  | .NET 11 |  |
| FEAT-21-002 | portable automated | `BlobStoreTests.Ingest_rejects_content_longer_than_declared` | Mauve.Storage maintainers |  | .NET 11 |  |
| FEAT-21-002 | portable automated | `BlobStoreTests.Ingest_verifies_and_publishes_content` | Mauve.Storage maintainers |  | .NET 11 |  |
| FEAT-21-002 | portable automated | `BlobStoreTests.Verification_detects_a_corrupted_blob` | Mauve.Storage maintainers |  | .NET 11 |  |
| FEAT-21-002 | portable automated | `BlobStoreTests.Writer_computes_the_digest_of_unknown_content` | Mauve.Storage maintainers |  | .NET 11 |  |
| FEAT-21-002 | portable automated | `IdentifierTests.Digest_parses_formats_and_computes_sha256` | Mauve.Storage maintainers |  | .NET 11 |  |
| FEAT-21-002 | portable automated | `IdentifierTests.Digest_rejects_malformed_values` | Mauve.Storage maintainers |  | .NET 11 |  |
| FEAT-21-002 | portable automated | `IdentifierTests.Digest_supports_sha512` | Mauve.Storage maintainers |  | .NET 11 |  |
| FEAT-21-003 | environment-gated automated | `PrivilegedStorageTests.Btrfs_commit_key_collision_keeps_released_active_snapshot_writable` | Mauve.Storage maintainers | portable | Linux; root; MAUVE_STORAGE_PRIVILEGED_TESTS=1 | Skipped, never passed, when the Privileged lane is unavailable. |
| FEAT-21-003 | environment-gated automated | `PrivilegedStorageTests.Failed_btrfs_commit_restores_a_released_active_snapshot_to_writable_state` | Mauve.Storage maintainers | portable | Linux; root; MAUVE_STORAGE_PRIVILEGED_TESTS=1 | Skipped, never passed, when the Privileged lane is unavailable. |
| FEAT-21-003 | portable automated | `SnapshotStoreTests.A_store_reopens_with_its_recorded_backend_and_content` | Mauve.Storage maintainers |  | .NET 11 |  |
| FEAT-21-003 | portable automated | `SnapshotStoreTests.Failed_commit_directory_sync_does_not_leave_a_dangling_published_name` | Mauve.Storage maintainers |  | .NET 11 |  |
| FEAT-21-003 | portable automated | `SnapshotStoreTests.Failed_commit_preserves_a_reopened_active_snapshot` | Mauve.Storage maintainers |  | .NET 11 |  |
| FEAT-21-003 | portable automated | `SnapshotStoreTests.Snapshot_lookups_wait_until_commit_publication_is_durable` | Mauve.Storage maintainers |  | .NET 11 |  |
| FEAT-21-003 | portable automated | `SnapshotStoreTests.Unverifiable_commit_rollback_retains_the_snapshot` | Mauve.Storage maintainers |  | .NET 11 |  |
| FEAT-21-003 | portable automated | `StoreOpenTests.An_unknown_backend_record_fails_closed` | Mauve.Storage maintainers |  | .NET 11 |  |
| FEAT-21-003 | portable automated | `StoreOpenTests.Exclusive_process_access_requires_a_private_root_and_releases_on_dispose` | Mauve.Storage maintainers |  | .NET 11 |  |
| FEAT-21-003 | portable automated | `StoreOpenTests.Reopening_after_a_crash_discards_interrupted_publications_and_keeps_published_content` | Mauve.Storage maintainers |  | .NET 11 |  |
| FEAT-21-004 | environment-gated automated | `PrivilegedStorageTests.Auto_selects_the_preferred_backend_for_the_underlying_filesystem` | Mauve.Storage maintainers | portable | Linux; root; MAUVE_STORAGE_PRIVILEGED_TESTS=1 | Skipped, never passed, when the Privileged lane is unavailable. |
| FEAT-21-004 | portable automated | `SnapshotStoreTests.Reflink_fails_closed_without_clone_support_unless_copy_fallback_is_allowed` | Mauve.Storage maintainers |  | .NET 11 |  |
| FEAT-21-004 | environment-gated automated | `SnapshotStoreTests.Root_identity_fails_closed_for_unprivileged_callers` | Mauve.Storage maintainers | portable | Environment lane NonRoot | Skipped, never passed, when the NonRoot lane is unavailable. |
| FEAT-21-004 | portable automated | `StoreOpenTests.An_unconfigured_or_unsupported_explicit_backend_fails_closed_with_every_reason` | Mauve.Storage maintainers |  | .NET 11 |  |
| FEAT-21-004 | portable automated | `StoreOpenTests.Auto_selects_the_first_supported_backend_in_btrfs_reflink_overlay_order` | Mauve.Storage maintainers |  | .NET 11 |  |
| FEAT-21-005 | portable automated | `IdentifierTests.Snapshot_keys_accept_the_documented_grammar` | Mauve.Storage maintainers |  | .NET 11 |  |
| FEAT-21-005 | portable automated | `IdentifierTests.Snapshot_keys_are_bounded` | Mauve.Storage maintainers |  | .NET 11 |  |
| FEAT-21-005 | portable automated | `IdentifierTests.Snapshot_keys_reject_paths_and_unsafe_characters` | Mauve.Storage maintainers |  | .NET 11 |  |
| FEAT-21-005 | portable automated | `SnapshotStoreTests.Committed_children_report_their_changes_relative_to_the_parent` | Mauve.Storage maintainers |  | .NET 11 |  |
| FEAT-21-005 | portable automated | `SnapshotStoreTests.Disposing_an_uncommitted_snapshot_removes_it` | Mauve.Storage maintainers |  | .NET 11 |  |
| FEAT-21-005 | portable automated | `SnapshotStoreTests.Duplicate_keys_and_missing_parents_fail_with_stable_codes` | Mauve.Storage maintainers |  | .NET 11 |  |
| FEAT-21-005 | portable automated | `SnapshotStoreTests.Parent_resolution_waits_for_the_names_lock_before_creating_a_child` | Mauve.Storage maintainers |  | .NET 11 |  |
| FEAT-21-006 | portable automated | `MountPlanTests.Immutability_mode_is_reported_as_a_capability` | Mauve.Storage maintainers |  | .NET 11 |  |
| FEAT-21-006 | environment-gated automated | `PrivilegedStorageTests.Btrfs_advisory_immutability_leaves_committed_subvolumes_writable` | Mauve.Storage maintainers | portable | Linux; root; MAUVE_STORAGE_PRIVILEGED_TESTS=1 | Skipped, never passed, when the Privileged lane is unavailable. |
| FEAT-21-007 | environment-gated automated | `PrivilegedStorageTests.Overlay_mounts_the_deepest_accepted_chain` | Mauve.Storage maintainers | portable | Linux; root; MAUVE_STORAGE_PRIVILEGED_TESTS=1 | Skipped, never passed, when the Privileged lane is unavailable. |
| FEAT-21-007 | portable automated | `SnapshotStoreTests.Overlay_chains_are_bounded_by_the_kernel_lower_layer_limit` | Mauve.Storage maintainers |  | .NET 11 |  |
| FEAT-21-007 | portable automated | `SnapshotStoreTests.Overlay_plans_stack_lower_layers_with_the_newest_first` | Mauve.Storage maintainers |  | .NET 11 |  |
| FEAT-21-007 | portable automated | `SnapshotStoreTests.Test_store_cleanup_does_not_follow_directory_symlinks` | Mauve.Storage maintainers |  | .NET 11 |  |
| FEAT-21-008 | environment-gated automated | `PrivilegedStorageTests.Btrfs_commits_are_read_only_subvolumes_and_quotas_are_enforced` | Mauve.Storage maintainers | portable | Linux; root; MAUVE_STORAGE_PRIVILEGED_TESTS=1 | Skipped, never passed, when the Privileged lane is unavailable. |
| FEAT-21-008 | environment-gated automated | `PrivilegedStorageTests.Btrfs_satisfies_the_shared_diff_commit_and_export_contracts` | Mauve.Storage maintainers | portable | Linux; root; MAUVE_STORAGE_PRIVILEGED_TESTS=1 | Skipped, never passed, when the Privileged lane is unavailable. |
| FEAT-21-009 | environment-gated automated | `PrivilegedStorageTests.Reflink_on_xfs_clones_without_copy_fallback_and_enforces_project_quotas` | Mauve.Storage maintainers | portable | Linux; root; MAUVE_STORAGE_PRIVILEGED_TESTS=1 | Skipped, never passed, when the Privileged lane is unavailable. |
| FEAT-21-009 | portable automated | `SnapshotStoreTests.Reflink_children_contain_the_full_parent_tree` | Mauve.Storage maintainers |  | .NET 11 |  |
| FEAT-21-010 | portable automated | `OciLayerStoreTests.A_cached_chain_cannot_bypass_a_stricter_entry_limit` | Mauve.Storage maintainers |  | .NET 11 |  |
| FEAT-21-010 | portable automated | `OciLayerStoreTests.A_chain_without_provenance_is_not_reused_or_overwritten` | Mauve.Storage maintainers |  | .NET 11 |  |
| FEAT-21-010 | portable automated | `OciLayerStoreTests.A_permissively_unpacked_chain_cannot_bypass_strict_policy` | Mauve.Storage maintainers |  | .NET 11 |  |
| FEAT-21-010 | environment-gated automated | `OciLayerStoreTests.A_squashed_chain_is_not_reused_for_mapped_ownership` | Mauve.Storage maintainers | portable | Linux; mapped user namespace helper; MAUVE_STORAGE_MAPPED_TESTS=1 | Skipped, never passed, when the Mapped lane is unavailable. |
| FEAT-21-010 | portable automated | `OciLayerStoreTests.Disallowed_extended_attributes_can_be_dropped_and_exact_allow_list_entries_are_not_prefixes` | Mauve.Storage maintainers |  | .NET 11 |  |
| FEAT-21-010 | portable automated | `OciLayerStoreTests.Enforces_per_layer_limits` | Mauve.Storage maintainers |  | .NET 11 |  |
| FEAT-21-010 | portable automated | `OciLayerStoreTests.Extended_attributes_outside_the_allow_list_are_rejected_by_default` | Mauve.Storage maintainers |  | .NET 11 |  |
| FEAT-21-010 | portable automated | `OciLayerStoreTests.Full_fidelity_keeps_what_the_strict_profile_strips` | Mauve.Storage maintainers |  | .NET 11 |  |
| FEAT-21-010 | portable automated | `OciLayerStoreTests.Id_shifts_map_into_the_host_range_and_reject_ids_outside_it` | Mauve.Storage maintainers |  | .NET 11 |  |
| FEAT-21-010 | portable automated | `OciLayerStoreTests.Rejects_unsupported_media_types_and_missing_blobs` | Mauve.Storage maintainers |  | .NET 11 |  |
| FEAT-21-010 | portable automated | `OciLayerStoreTests.Reused_chain_keeps_all_layer_blobs_leased_until_the_caller_releases_them` | Mauve.Storage maintainers |  | .NET 11 |  |
| FEAT-21-010 | portable automated | `OciLayerStoreTests.Reused_chain_rejects_a_blob_removed_after_its_original_lease_ended` | Mauve.Storage maintainers |  | .NET 11 |  |
| FEAT-21-010 | portable automated | `OciLayerStoreTests.Reused_chain_rejects_a_blob_whose_size_has_changed` | Mauve.Storage maintainers |  | .NET 11 |  |
| FEAT-21-010 | portable automated | `OciLayerStoreTests.Unpacks_a_layer_chain_and_reuses_existing_chains` | Mauve.Storage maintainers |  | .NET 11 |  |
| FEAT-21-010 | environment-gated automated | `PrivilegedStorageTests.Id_shifted_unpack_writes_host_ids_and_rejects_ids_outside_the_range` | Mauve.Storage maintainers | portable | Linux; root; MAUVE_STORAGE_PRIVILEGED_TESTS=1 | Skipped, never passed, when the Privileged lane is unavailable. |
| FEAT-21-010 | portable automated | `TarCodecTests.Reads_archives_written_by_the_base_class_library` | Mauve.Storage maintainers |  | .NET 11 |  |
| FEAT-21-010 | portable automated | `TarCodecTests.Rejects_a_corrupted_header_checksum` | Mauve.Storage maintainers |  | .NET 11 |  |
| FEAT-21-010 | portable automated | `TarCodecTests.Rejects_archives_truncated_inside_content` | Mauve.Storage maintainers |  | .NET 11 |  |
| FEAT-21-010 | portable automated | `TarCodecTests.Round_trips_long_names_large_ids_and_binary_extended_attributes` | Mauve.Storage maintainers |  | .NET 11 |  |
| FEAT-21-011 | portable automated | `OciLayerStoreTests.Strict_policy_rejects_unsafe_entries` | Mauve.Storage maintainers |  | .NET 11 |  |
| FEAT-21-011 | portable automated | `OciLayerStoreTests.Strict_policy_rewrites_contained_absolute_symlinks_and_masks_modes` | Mauve.Storage maintainers |  | .NET 11 |  |
| FEAT-21-011 | environment-gated automated | `PrivilegedStorageTests.Full_oci_unpack_preserves_ownership_devices_and_whiteouts_in_a_mounted_rootfs` | Mauve.Storage maintainers | portable | Linux; root; MAUVE_STORAGE_PRIVILEGED_TESTS=1 | Skipped, never passed, when the Privileged lane is unavailable. |
| FEAT-21-012 | portable automated | `IdentifierTests.Chain_ids_follow_the_oci_image_spec` | Mauve.Storage maintainers |  | .NET 11 |  |
| FEAT-21-012 | portable automated | `IdentifierTests.Media_types_map_to_compression` | Mauve.Storage maintainers |  | .NET 11 |  |
| FEAT-21-012 | portable automated | `IdentifierTests.Unknown_media_types_are_not_mapped` | Mauve.Storage maintainers |  | .NET 11 |  |
| FEAT-21-012 | portable automated | `OciLayerStoreTests.A_cached_chain_cannot_hide_a_mismatched_compressed_layer` | Mauve.Storage maintainers |  | .NET 11 |  |
| FEAT-21-012 | portable automated | `OciLayerStoreTests.Rejects_a_layer_whose_content_does_not_match_its_diff_id` | Mauve.Storage maintainers |  | .NET 11 |  |
| FEAT-21-012 | portable automated | `OciLayerStoreTests.Rejects_corrupted_compressed_content_with_a_stable_code` | Mauve.Storage maintainers |  | .NET 11 |  |
| FEAT-21-012 | portable automated | `OciLayerStoreTests.Unpack_accepts_a_valid_sha512_compressed_blob` | Mauve.Storage maintainers |  | .NET 11 |  |
| FEAT-21-012 | portable automated | `OciLayerStoreTests.Unpack_rejects_a_same_sized_blob_with_a_changed_compressed_digest` | Mauve.Storage maintainers |  | .NET 11 |  |
| FEAT-21-012 | portable automated | `TarCodecTests.Zstd_frames_declaring_a_window_above_the_limit_are_rejected` | Mauve.Storage maintainers |  | .NET 11 |  |
| FEAT-21-012 | portable automated | `TarCodecTests.Zstd_rejects_truncated_frames` | Mauve.Storage maintainers |  | .NET 11 |  |
| FEAT-21-012 | portable automated | `TarCodecTests.Zstd_round_trips` | Mauve.Storage maintainers |  | .NET 11 |  |
| FEAT-21-013 | portable automated | `OciLayerStoreTests.Commits_a_container_to_a_reusable_layer_and_blob` | Mauve.Storage maintainers |  | .NET 11 |  |
| FEAT-21-013 | portable automated | `OciLayerStoreTests.Exports_a_snapshot_diff_as_a_deterministic_layer` | Mauve.Storage maintainers |  | .NET 11 |  |
| FEAT-21-013 | portable automated | `OciLayerStoreTests.Reserved_keys_are_rejected_for_containers` | Mauve.Storage maintainers |  | .NET 11 |  |
| FEAT-21-013 | portable automated | `TarCodecTests.Output_is_deterministic` | Mauve.Storage maintainers |  | .NET 11 |  |
| FEAT-21-014 | portable automated | `BlobStoreTests.Eviction_keeps_leased_and_referenced_blobs_and_removes_the_rest` | Mauve.Storage maintainers |  | .NET 11 |  |
| FEAT-21-014 | portable automated | `GarbageCollectionTests.Eviction_removes_blobs_and_snapshots_in_least_recently_used_order_until_the_target_is_met` | Mauve.Storage maintainers |  | .NET 11 |  |
| FEAT-21-014 | portable automated | `GarbageCollectionTests.Free_space_and_size_targets_stop_eviction_when_met_and_report_when_unreachable` | Mauve.Storage maintainers |  | .NET 11 |  |
| FEAT-21-014 | portable automated | `GarbageCollectionTests.Leases_held_by_other_processes_protect_content_until_released_or_the_holder_dies` | Mauve.Storage maintainers |  | .NET 11 |  |
| FEAT-21-014 | portable automated | `GarbageCollectionTests.The_store_eviction_policy_applies_when_a_collection_does_not_override_it` | Mauve.Storage maintainers |  | .NET 11 |  |
| FEAT-21-014 | portable automated | `SnapshotStoreTests.Eviction_removes_unreferenced_committed_snapshots_only_after_leases_end` | Mauve.Storage maintainers |  | .NET 11 |  |
| FEAT-21-014 | portable automated | `SnapshotStoreTests.Parents_with_children_cannot_be_removed` | Mauve.Storage maintainers |  | .NET 11 |  |
| FEAT-21-014 | portable automated | `SnapshotStoreTests.Protecting_a_committed_snapshot_waits_for_the_names_lock_and_cancellation_does_not_protect_it` | Mauve.Storage maintainers |  | .NET 11 |  |
| FEAT-21-014 | portable automated | `SnapshotStoreTests.Snapshot_reference_resolution_waits_for_the_names_lock_before_publication` | Mauve.Storage maintainers |  | .NET 11 |  |
| FEAT-21-015 | environment-gated automated | `PrivilegedStorageTests.Overlay_on_ext4_enforces_project_quotas` | Mauve.Storage maintainers | portable | Linux; root; MAUVE_STORAGE_PRIVILEGED_TESTS=1 | Skipped, never passed, when the Privileged lane is unavailable. |
| FEAT-21-015 | environment-gated automated | `PrivilegedStorageTests.Quota_requests_fail_closed_on_ext4_without_project_quota` | Mauve.Storage maintainers | portable | Linux; root; MAUVE_STORAGE_PRIVILEGED_TESTS=1 | Skipped, never passed, when the Privileged lane is unavailable. |
| FEAT-21-015 | portable automated | `SnapshotStoreTests.Quota_requests_fail_closed_when_the_backend_cannot_enforce_them` | Mauve.Storage maintainers |  | .NET 11 |  |
| FEAT-21-016 | environment-gated automated | `MappedStorageTests.A_mapped_store_cannot_be_reopened_under_another_identity` | Mauve.Storage maintainers | portable | Linux; mapped user namespace helper; MAUVE_STORAGE_MAPPED_TESTS=1 | Skipped, never passed, when the Mapped lane is unavailable. |
| FEAT-21-016 | environment-gated automated | `MappedStorageTests.Mapped_identity_is_rejected_outside_a_user_namespace_root` | Mauve.Storage maintainers | portable | Environment lane NonRoot | Skipped, never passed, when the NonRoot lane is unavailable. |
| FEAT-21-016 | environment-gated automated | `MappedStorageTests.Mapped_nonzero_owner_content_survives_commit_read_export_and_removal` | Mauve.Storage maintainers | portable | Linux; mapped user namespace helper; MAUVE_STORAGE_MAPPED_TESTS=1 | Skipped, never passed, when the Mapped lane is unavailable. |
| FEAT-21-016 | environment-gated automated | `MappedStorageTests.Nonzero_ownership_and_restrictive_modes_survive_unpack_and_clone` | Mauve.Storage maintainers | portable | Linux; mapped user namespace helper; MAUVE_STORAGE_MAPPED_TESTS=1 | Skipped, never passed, when the Mapped lane is unavailable. |
| FEAT-21-016 | environment-gated automated | `RootlessStorageTests.A_rootless_overlay_container_runs_in_a_rootless_sandbox_and_commits_its_changes` | Mauve.Storage maintainers | portable | Linux; unprivileged user namespaces; MAUVE_STORAGE_ROOTLESS_TESTS=1 | Skipped, never passed, when the Rootless lane is unavailable. |
| FEAT-21-017 | portable automated | `MountPlanTests.Overlay_container_plans_default_to_nosuid_and_nodev` | Mauve.Storage maintainers |  | .NET 11 |  |
| FEAT-21-017 | portable automated | `MountPlanTests.View_plans_are_read_only_and_options_are_honoured` | Mauve.Storage maintainers |  | .NET 11 |  |
| FEAT-21-018 | portable automated | `DiagnosticsTests.Diagnostic_catalogue_is_complete_and_stable` | Mauve.Storage maintainers |  | .NET 11 |  |
| FEAT-21-018 | portable automated | `DiagnosticsTests.Exceptions_carry_their_code_in_the_message` | Mauve.Storage maintainers |  | .NET 11 |  |
| FEAT-21-018 | portable automated | `DiagnosticsTests.Meter_records_ingested_bytes_unpack_outcomes_and_reclaimed_bytes` | Mauve.Storage maintainers |  | .NET 11 |  |
| FEAT-21-019 | portable automated | `OciLayerStoreTests.Lazy_materialization_fails_closed` | Mauve.Storage maintainers |  | .NET 11 |  |
| FEAT-21-020 | environment-gated automated | `PerformanceTests.Commit_export_stays_within_the_allocation_baseline` | Mauve.Storage maintainers | portable | Environment lane OptimizedBuild | Skipped, never passed, when the OptimizedBuild lane is unavailable. |
| FEAT-21-020 | environment-gated automated | `PerformanceTests.Layer_unpack_stays_within_the_allocation_and_latency_baselines` | Mauve.Storage maintainers | portable | Environment lane OptimizedBuild | Skipped, never passed, when the OptimizedBuild lane is unavailable. |
| FEAT-21-020 | environment-gated automated | `PerformanceTests.Overlay_container_preparation_stays_within_the_latency_baseline` | Mauve.Storage maintainers | portable | Environment lane OptimizedBuild | Skipped, never passed, when the OptimizedBuild lane is unavailable. |
| FEAT-21-021 | portable automated | `ContainedTreeReaderTests.Changed_or_replaced_pinned_files_fail_without_reading_the_replacement` | Mauve.Storage maintainers |  | .NET 11 |  |
| FEAT-21-021 | portable automated | `ContainedTreeReaderTests.Contained_reads_follow_links_only_within_the_pinned_root` | Mauve.Storage maintainers |  | .NET 11 |  |
| FEAT-21-021 | portable automated | `ContainedTreeReaderTests.Contained_reads_reject_invalid_paths_special_files_and_size_overruns` | Mauve.Storage maintainers |  | .NET 11 |  |
| FEAT-21-021 | portable automated | `ContainedTreeReaderTests.Directory_listing_is_bounded_sorted_and_rejects_mutation` | Mauve.Storage maintainers |  | .NET 11 |  |
| FEAT-21-021 | environment-gated automated | `PrivilegedStorageTests.Contained_reader_rejects_crossing_a_mount` | Mauve.Storage maintainers | portable | Linux; root; MAUVE_STORAGE_PRIVILEGED_TESTS=1 | Skipped, never passed, when the Privileged lane is unavailable. |
| FEAT-21-022 | portable automated | `SnapshotReaderTests.Advisory_and_missing_or_active_snapshots_are_rejected_without_leases` | Mauve.Storage maintainers |  | .NET 11 |  |
| FEAT-21-022 | portable automated | `SnapshotReaderTests.Full_tree_reader_follows_contained_links_and_keeps_its_snapshot_leased` | Mauve.Storage maintainers |  | .NET 11 |  |
| FEAT-21-023 | environment-gated automated | `PrivilegedStorageTests.Overlay_reader_agrees_with_a_real_mounted_image_on_visible_entries` | Mauve.Storage maintainers | portable | Linux; root; MAUVE_STORAGE_PRIVILEGED_TESTS=1 | Skipped, never passed, when the Privileged lane is unavailable. |
| FEAT-21-023 | portable automated | `SnapshotReaderTests.Overlay_reader_merges_layers_and_resolves_links_in_the_merged_tree` | Mauve.Storage maintainers |  | .NET 11 |  |
| FEAT-21-023 | portable automated | `SnapshotReaderTests.Overlay_reader_rejects_an_unsupported_opaque_attribute` | Mauve.Storage maintainers |  | .NET 11 |  |
| FEAT-21-024 | portable automated | `PinnedSnapshotMountPlanTests.Committed_overlay_view_pins_ordered_lowers_and_rejects_malformed_plans` | Mauve.Storage maintainers |  | .NET 11 |  |
| FEAT-21-024 | portable automated | `PinnedSnapshotMountPlanTests.Committed_view_plan_is_read_only_and_disposable` | Mauve.Storage maintainers |  | .NET 11 |  |
| FEAT-21-024 | portable automated | `PinnedSnapshotMountPlanTests.Full_tree_plan_is_disposable_and_rejects_use_after_disposal` | Mauve.Storage maintainers |  | .NET 11 |  |
| FEAT-21-024 | portable automated | `PinnedSnapshotMountPlanTests.Overlay_plan_rejects_incomplete_unsupported_or_changed_parameters` | Mauve.Storage maintainers |  | .NET 11 |  |
| FEAT-21-024 | environment-gated automated | `RootlessStorageTests.Pinned_committed_overlay_view_is_mounted_read_only_in_a_mapped_sandbox` | Mauve.Storage maintainers | portable | Linux; mapped user namespace helper; MAUVE_STORAGE_MAPPED_TESTS=1 | Skipped, never passed, when the Mapped lane is unavailable. |
| FEAT-21-025 | portable automated | `StoreOpenTests.Pinned_open_rejects_insecure_directory_permissions_without_initializing_store` | Mauve.Storage maintainers |  | .NET 11 |  |
| FEAT-21-025 | portable automated | `StoreOpenTests.Pinned_open_rejects_non_directory_handles_without_mutating_the_named_path` | Mauve.Storage maintainers |  | .NET 11 |  |
| FEAT-21-025 | portable automated | `StoreOpenTests.Pinned_open_uses_the_directory_handle_after_path_replacement_and_refuses_path_plans` | Mauve.Storage maintainers |  | .NET 11 |  |
| FEAT-21-026 | portable automated | `ContainedTreeReaderTests.Streamed_copy_accepts_files_larger_than_bounded_memory_reads` | Mauve.Storage maintainers |  | .NET 11 |  |
| FEAT-21-026 | portable automated | `ContainedTreeReaderTests.Streamed_copy_detects_mutation_and_observes_cancellation` | Mauve.Storage maintainers |  | .NET 11 |  |
| FEAT-21-026 | portable automated | `ContainedTreeReaderTests.Streamed_copy_rejects_links_special_files_and_limits_without_writing` | Mauve.Storage maintainers |  | .NET 11 |  |
| FEAT-21-026 | portable automated | `SnapshotReaderTests.Streamed_full_tree_copy_uses_lease_and_rejects_overlay` | Mauve.Storage maintainers |  | .NET 11 |  |
| FEAT-21-027 | portable automated | `ContainedTreeReaderTests.No_link_inspection_rejects_parent_links_and_bounds_and_detects_changes` | Mauve.Storage maintainers |  | .NET 11 |  |
| FEAT-21-027 | portable automated | `SnapshotReaderTests.No_link_full_tree_inspection_rejects_overlay` | Mauve.Storage maintainers |  | .NET 11 |  |
| FEAT-21-028 | portable automated | `ContainedTreeReaderTests.Merged_copy_rejects_replacement_after_layer_selection` | Mauve.Storage maintainers |  | .NET 11 |  |
| FEAT-21-028 | portable automated | `SnapshotReaderTests.Merged_file_consumer_is_bounded_nonreentrant_and_requires_complete_read` | Mauve.Storage maintainers |  | .NET 11 |  |
| FEAT-21-028 | portable automated | `SnapshotReaderTests.Merged_no_link_reads_respect_overlay_visibility_and_reject_links` | Mauve.Storage maintainers |  | .NET 11 |  |
| FEAT-21-029 | portable automated | `SnapshotReaderTests.Full_tree_merged_no_link_listing_rejects_links_and_enforces_limits` | Mauve.Storage maintainers |  | .NET 11 |  |
| FEAT-21-029 | portable automated | `SnapshotReaderTests.Merged_no_link_listing_respects_visibility_and_rejects_directory_links` | Mauve.Storage maintainers |  | .NET 11 |  |
| FEAT-21-030 | portable automated | `GarbageCollectionTests.Snapshot_only_eviction_bounds_inventory_before_deletion` | Mauve.Storage maintainers |  | .NET 11 |  |
| FEAT-21-030 | portable automated | `GarbageCollectionTests.Snapshot_only_eviction_breaks_equal_last_use_ties_by_key` | Mauve.Storage maintainers |  | .NET 11 |  |
| FEAT-21-030 | portable automated | `GarbageCollectionTests.Snapshot_only_eviction_fails_without_deleting_when_last_use_metadata_is_missing` | Mauve.Storage maintainers |  | .NET 11 |  |
| FEAT-21-030 | portable automated | `GarbageCollectionTests.Snapshot_only_eviction_includes_live_lease_entries_in_its_bound` | Mauve.Storage maintainers |  | .NET 11 |  |
| FEAT-21-030 | portable automated | `GarbageCollectionTests.Snapshot_only_eviction_rejects_malformed_parent_metadata_without_deleting` | Mauve.Storage maintainers |  | .NET 11 |  |
| FEAT-21-030 | portable automated | `GarbageCollectionTests.Snapshot_only_eviction_rejects_malformed_reference_and_cancellation_without_deleting` | Mauve.Storage maintainers |  | .NET 11 |  |
| FEAT-21-030 | portable automated | `GarbageCollectionTests.Snapshot_only_eviction_respects_lru_parents_references_leases_and_blobs` | Mauve.Storage maintainers |  | .NET 11 |  |
| FEAT-21-031 | environment-gated automated | `RootlessStorageTests.Pinned_full_tree_entries_mount_without_exposing_siblings` | Mauve.Storage maintainers | portable | Linux; mapped user namespace helper; MAUVE_STORAGE_MAPPED_TESTS=1 | Skipped, never passed, when the Mapped lane is unavailable. |
| FEAT-21-031 | portable automated | `SnapshotReaderTests.Entry_handles_reject_delta_tree_snapshots` | Mauve.Storage maintainers |  | .NET 11 |  |
| FEAT-21-031 | portable automated | `SnapshotReaderTests.Full_tree_entry_handles_are_contained_typed_and_leased` | Mauve.Storage maintainers |  | .NET 11 |  |
| FEAT-21-032 | environment-gated automated | `PrivilegedStorageTests.Btrfs_pin_verification_distinguishes_subvolumes_with_the_same_inode` | Mauve.Storage maintainers | portable | Linux; root; MAUVE_STORAGE_PRIVILEGED_TESTS=1 | Skipped, never passed, when the Privileged lane is unavailable. |
| FEAT-21-032 | environment-gated automated | `PrivilegedStorageTests.Pinned_reader_rejects_another_filesystem_with_the_same_inode` | Mauve.Storage maintainers | portable | Linux; root; MAUVE_STORAGE_PRIVILEGED_TESTS=1 | Skipped, never passed, when the Privileged lane is unavailable. |
| FEAT-21-032 | portable automated | `SnapshotReaderTests.Pinned_identity_rejects_an_unavailable_inode` | Mauve.Storage maintainers |  | .NET 11 |  |
| FEAT-21-032 | portable automated | `SnapshotReaderTests.Pinned_reader_rejects_replaced_snapshot_roots_and_committed_name` | Mauve.Storage maintainers |  | .NET 11 |  |
| FEAT-21-033 | portable automated | `SnapshotReaderTests.Pinned_reader_rejects_replaced_store_root_path_and_recovers_after_restoration` | Mauve.Storage maintainers |  | .NET 11 |  |
| FEAT-21-034 | environment-gated automated | `PrivilegedStorageTests.Entry_pin_comparison_is_not_supported_on_btrfs` | Mauve.Storage maintainers | portable | Linux; root; MAUVE_STORAGE_PRIVILEGED_TESTS=1 | Skipped, never passed, when the Privileged lane is unavailable. |
| FEAT-21-034 | portable automated | `SnapshotReaderTests.Selected_entry_pins_reject_replacement_and_recover_after_restoration` | Mauve.Storage maintainers |  | .NET 11 |  |


Use one row for each validation method. The method must be one of
**missing**, **manual**, **portable automated**,
**environment-gated automated**, or **waived**. List the applicable target
IDs, or leave the target cell empty when the method applies to every target
for that requirement.

Link to the test or procedure. Name any required environment or other
prerequisite. Keep run results separate from the planned method. A missing
or unavailable check is a gap, not a pass. A non-C# automated check must
link to a procedure file in this repository.

A waiver needs an approver, an owner, a reason, and an expiry. Record
`approver: Name; reason: Explanation; expiry: YYYY-MM-DD` in the final
column. A waiver accepts a gap; it does not turn the requirement into a
passing test.

The source declaration check validates the ledger but does not combine it
with test-run reports. The evidence matrix can combine the ledger with TRX,
manual, and procedure reports. It is report-only unless you run it with
`--verify`. See the
[Mauve.Governance validation-target guide](https://github.com/mauve/Mauve.Governance/blob/main/docs/validation-targets.md).
