using Dapper;

// Compile-time Dapper: every query in this assembly gets a generated, reflection-free interceptor (needed for Native AOT).
[module: DapperAot]
