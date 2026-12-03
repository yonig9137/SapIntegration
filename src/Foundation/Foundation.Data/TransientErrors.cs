using System;
using System.Collections.Generic;
using Microsoft.Data.SqlClient;

namespace Foundation.Data
{
    /// <summary>Decides which SQL Server errors are worth retrying.</summary>
    internal static class TransientErrors
    {
        private static readonly HashSet<int> Numbers = new HashSet<int>
        {
            1205,   // deadlock victim
            -2,     // client timeout
            233, 64, 10053, 10054, 10060, // connection dropped / transport errors
            4060,   // cannot open database (failover / restore in progress)
            40197, 40501, 40613, 49918, 49919, 49920, // Azure SQL throttling / failover
        };

        public static bool IsTransient(Exception ex)
        {
            if (ex is SqlException sql)
            {
                foreach (SqlError error in sql.Errors)
                    if (Numbers.Contains(error.Number)) return true;
                return false;
            }
            return ex is TimeoutException;
        }

        public static bool IsDeadlock(Exception ex)
        {
            if (!(ex is SqlException sql)) return false;
            foreach (SqlError error in sql.Errors)
                if (error.Number == 1205) return true;
            return false;
        }
    }
}
