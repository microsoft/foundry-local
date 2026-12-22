// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

// Many tests in this assembly redirect Console.Out / Console.Error to capture
// CLI output. The redirection targets a process-global singleton, so running
// those tests in parallel causes captured buffers to bleed between threads.
// Disable parallelization for the whole assembly — tests are fast and the
// safety outweighs the small wall-clock cost.
[assembly: Xunit.CollectionBehavior(DisableTestParallelization = true)]
