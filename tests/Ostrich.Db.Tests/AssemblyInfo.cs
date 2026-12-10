// Test classes each migrate their own database, but the group roles in 0001 are
// cluster-wide: two classes migrating at once on a fresh server race to create
// them. Run the classes one after another.
[assembly: CollectionBehavior(DisableTestParallelization = true)]
