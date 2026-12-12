// SPDX-License-Identifier: Apache-2.0

// Each driver waits for real frame intervals and owns its own terminal and fixtures.
[assembly: Parallelize(Workers = 4, Scope = ExecutionScope.MethodLevel)]
