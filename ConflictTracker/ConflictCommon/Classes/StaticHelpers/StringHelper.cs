using System;
using System.Collections.Generic;
using System.Text;

namespace ConflictCommon.Classes.StaticHelpers
{
    /// <summary>
    /// Helper class to provide eas formatting of date types to a nice format for an SLM. 
    /// </summary>
    public  static class StringHelper
    {
        /// <summary>
        /// Converts a DateTime to a string formatted for SLM, e.g., "January 1st, 2024".
        /// </summary>
        /// <param name="date"></param>
        /// <returns>string, e.g. "January 1st, 2024".</returns>
        public static string FormatDateForSLM(DateTime date)
        {
            string formatted = $"{date:MMMM} {date.Day}{GetOrdinalSuffix(date.Day)}, {date:yyyy}";
            return formatted;
        }

        private static string GetOrdinalSuffix(int day)
        {
            if (day % 100 >= 11 && day % 100 <= 13)
                return "th";

            return (day % 10) switch
            {
                1 => "st",
                2 => "nd",
                3 => "rd",
                _ => "th"
            };
        }
    }
}
