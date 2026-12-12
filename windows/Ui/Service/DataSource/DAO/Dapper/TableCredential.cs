using System;
using _1RM.Model.Protocol.Base;
using _1RM.Service;
using Newtonsoft.Json;
using NUlid;

namespace _1RM.Service.DataSource.DAO.Dapper
{
    public class TableCredential
    {
        public const string TABLE_NAME = "Credentials";
        /// <summary>
        /// use for update, delete
        /// </summary>
        public string Id { get; set; } = string.Empty;
        /// <summary>
        /// use for find
        /// </summary>
        public string Name { get; set; } = string.Empty;
        public string Json { get; set; } = "";
        public string Hash { get; set; } = "";


        public static TableCredential FromCredential(Credential credential)
        {
            var stored = credential.CloneMe();
            stored.EncryptToDatabaseLevel();
            var tableCredential = new TableCredential()
            {
                Id = Ulid.NewUlid().ToString(),
                Name = credential.Name,
                Hash = "", // Legacy NOT NULL column. Matching is local to this process.
                Json = JsonConvert.SerializeObject(stored),
            };
            if (string.IsNullOrEmpty(tableCredential.Name))
            {
                tableCredential.Name = tableCredential.Id; // fallback to Id if Name is empty
            }
            return tableCredential;
        }

        public Credential? ToCredential()
        {
            try
            {
                var c = JsonConvert.DeserializeObject<Credential>(Json);
                if (c != null)
                {
                    c.DatabaseId = Id;
                    c.Name = Name;
                    c.GetHash();
                }
                return c;
            }
            catch (Exception e)
            {
                LocalDiagnostics.Record(LocalDiagnostics.Level.Error, e);
                return null;
            }
        }
    }



    internal static class TableCredentialHelperStatic
    {
        public static TableCredential ToTableCredential(this Credential credential)
        {
            return TableCredential.FromCredential(credential);
        }
    }
}