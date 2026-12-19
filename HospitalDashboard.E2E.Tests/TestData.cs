namespace HospitalDashboard.E2E.Tests;

public static class TestData
{
    public static async Task<List<string>> FreePatients(ApiClient api, int count)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var busy = (await api.GetAsync("/api/admissions")).EnumerateArray()
                .Where(a => a.GetProperty("status").GetString() == "Admitted")
                .Select(a => a.GetProperty("patientId").GetString()!)
                .ToHashSet();
            var free = (await api.GetAsync("/api/patients")).EnumerateArray()
                .Select(p => p.GetProperty("id").GetString()!)
                .Where(id => !busy.Contains(id)).ToList();
            if (free.Count >= count) return free.Take(count).ToList();

            for (var i = free.Count; i < count; i++)
            {
                var res = await api.PostAsync("/api/patients", new
                {
                    firstName = "E2E",
                    lastName = "Test" + Guid.NewGuid().ToString("N")[..8],
                    dob = "1990-01-01",
                    gender = "Other",
                    contactPhone = "555-0000"
                });
                res.EnsureSuccessStatusCode();
            }
        }
        throw new InvalidOperationException("Could not find or create enough free patients.");
    }

    public static async Task<List<string>> AvailableBeds(ApiClient api, int count)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var free = (await api.GetAsync("/api/beds")).EnumerateArray()
                .Where(b => b.GetProperty("status").GetString() == "Available")
                .Select(b => b.GetProperty("id").GetString()!).ToList();
            if (free.Count >= count) return free.Take(count).ToList();

            for (var i = free.Count; i < count; i++)
            {
                var res = await api.PostAsync("/api/beds", new
                {
                    ward = "E2E",
                    bedNumber = "E2E-" + Guid.NewGuid().ToString("N")[..6],
                    status = "Available"
                });
                res.EnsureSuccessStatusCode();
            }
        }
        throw new InvalidOperationException("Could not find or create enough available beds.");
    }
}
