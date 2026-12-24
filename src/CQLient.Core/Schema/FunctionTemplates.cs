using CQLient.Core.Cql;
using CQLient.Core.Session;

namespace CQLient.Core.Schema;

/// <summary>Working examples to start a function or an aggregate from, in the language the server runs.</summary>
public static class FunctionTemplates
{
    private static string Requirement(ServerInfo server) => server.IsScylla
        ? "-- ScyllaDB runs this only with these settings in scylla.yaml:\n--   enable_user_defined_functions: true\n--   experimental_features: [udf]\n"
        : "-- Cassandra runs this only with this setting in cassandra.yaml:\n--   user_defined_functions_enabled: true   (before 4.1: enable_user_defined_functions)\n";

    public static string Function(ServerInfo server, string keyspace) => Requirement(server) + $"""
        CREATE FUNCTION {CqlName.Quote(keyspace)}.area(width int, height int)
            RETURNS NULL ON NULL INPUT
            RETURNS int
            LANGUAGE {(server.IsScylla ? "lua" : "java")}
            AS $$ return width * height{(server.IsScylla ? "" : ";")} $$;
        """.ReplaceLineEndings("\n");

    public static string Aggregate(ServerInfo server, string keyspace)
    {
        var ks = CqlName.Quote(keyspace);
        var (language, add, divide) = server.IsScylla
            ? ("lua", """
                if val == nil then return state end
                    return {state[1] + 1, state[2] + val}
                """, """
                if state[1] == 0 then return nil end
                    return state[2] / state[1]
                """)
            : ("java", """
                if (val != null) {
                        state.setInt(0, state.getInt(0) + 1);
                        state.setLong(1, state.getLong(1) + val);
                    }
                    return state;
                """, """
                if (state.getInt(0) == 0) return null;
                    return (double) state.getLong(1) / state.getInt(0);
                """);
        return Requirement(server) + $"""
            -- An aggregate is built from functions, so use “Run all” for these three statements.

            -- Called for each row, with the state so far: here the number of values and their sum.
            CREATE FUNCTION {ks}.average_state(state tuple<int, bigint>, val int)
                CALLED ON NULL INPUT
                RETURNS tuple<int, bigint>
                LANGUAGE {language}
                AS $$
                {add}
                $$;

            -- Called once at the end, to turn the state into the result.
            CREATE FUNCTION {ks}.average_final(state tuple<int, bigint>)
                CALLED ON NULL INPUT
                RETURNS double
                LANGUAGE {language}
                AS $$
                {divide}
                $$;

            CREATE AGGREGATE {ks}.average(int)
                SFUNC average_state
                STYPE tuple<int, bigint>
                FINALFUNC average_final
                INITCOND (0, 0);
            """.ReplaceLineEndings("\n");
    }
}
