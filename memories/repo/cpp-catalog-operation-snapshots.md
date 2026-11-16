# Catalog Operation Snapshots

- `BaseModelCatalog::VariantPolicy` moves eligibility into one mutex-protected shared wrapper when constructed.
  Copying a policy or retaining eligibility on alias handles must not copy the underlying predicate or its memo.
- `EnsurePopulated` returns the policy used by a refresh. Listing, cold direct-ID integration, and cold history
  queries reuse that policy rather than taking another device snapshot immediately after population.
- Listing holds the catalog mutex through refresh and result assembly. A list without a metadata refresh creates
  a fresh policy and updates visibility and implicit defaults, preserving explicit and loaded selections.
- Remote policy predicates share immutable target/provider facts and a synchronized config-provider memo keyed
  by local model path. Failed reads are memoized too. New operations get new memos; retained default callbacks
  reuse their selection policy until the next selection or invalidated refresh.
- `InvalidateCache` and changed `SetRuntimeDevices` values force the next population to use fresh facts.
  Hosted names and targets are captured together under the device mutex; hosted capture never reads local hardware.
- Policies carry a catalog publication generation. Direct-ID network fetches run outside the catalog mutex;
  integration checks the retained generation under the mutex and uses a newer published policy when superseded.
  Invalidation also advances the generation and clears the published policy so a pending refresh cannot reuse stale facts.
- `CaptureVariantPolicy` and policy-aware listing let registry aliases reuse population's policy through fallback
  listing and retained-handle reconciliation. Capture before taking the alias mutex, including in retained callbacks.
- Remote policies own a snapshot-backed `IEpDetector` view. Azure metadata client creation takes that view explicitly;
  real listing/history filters must not consult the live detector again. Keep the operation policy alive while clients
  borrow the view, and pass the same policy through every endpoint and model-construction pass.
- Registry snapshots retain the separate device-type/provider map: the default `IEpDetector::GetExecutionTargets`
  fallback can collapse a provider registered on both GPU and NPU. Do not infer this map solely from fallback targets.
- Counting regressions live in `azure_model_catalog_test.cc` and `azure_registry_catalog_test.cc`; the base
  zero-copy regression is `DefaultSelectionSharesEligibilityWithoutCopyingItsSnapshotAcrossAliases`.