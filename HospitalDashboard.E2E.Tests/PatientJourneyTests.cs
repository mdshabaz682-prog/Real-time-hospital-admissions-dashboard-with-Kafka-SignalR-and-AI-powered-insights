using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Xunit.Sdk;

namespace HospitalDashboard.E2E.Tests;

[Trait("Category", "E2E")]
public class PatientJourneyTests
{
    [Fact]
    public async Task Admit_discharge_and_clean_moves_the_bed_through_every_state()
    {
        var api = await ApiClient.LoginAsync();
        var patient = (await TestData.FreePatients(api, 1))[0];
        var bed = (await TestData.AvailableBeds(api, 1))[0];

        var admissionId = await Admit(api, patient, bed);
        await WaitFor(async () => await BedStatus(api, bed) == "Occupied", "bed Occupied");
        await WaitFor(async () => await AdmissionStatus(api, admissionId) == "Admitted", "admission Admitted");

        Assert.True((await api.PostAsync($"/api/admissions/{admissionId}/discharge")).IsSuccessStatusCode);
        await WaitFor(async () => await BedStatus(api, bed) == "Cleaning", "bed Cleaning");
        Assert.Equal("Discharged", await AdmissionStatus(api, admissionId));

        Assert.True((await api.PostAsync($"/api/beds/{bed}/clean")).IsSuccessStatusCode);
        await WaitFor(async () => await BedStatus(api, bed) == "Available", "bed Available");
    }

    [Fact]
    public async Task A_patient_who_is_already_admitted_cannot_be_admitted_again()
    {
        var api = await ApiClient.LoginAsync();
        var patient = (await TestData.FreePatients(api, 1))[0];
        var beds = await TestData.AvailableBeds(api, 2);

        var admissionId = await Admit(api, patient, beds[0]);
        await WaitFor(async () => await BedStatus(api, beds[0]) == "Occupied", "bed Occupied");

        var second = await api.PostAsync("/api/admissions", new { patientId = patient, bedId = beds[1] });
        Assert.Equal(HttpStatusCode.BadRequest, second.StatusCode);

        await Cleanup(api, admissionId, beds[0]);
    }

    [Fact]
    public async Task Two_admissions_for_the_same_bed_admit_only_one_patient()
    {
        var api = await ApiClient.LoginAsync();
        var patients = await TestData.FreePatients(api, 2);
        var bed = (await TestData.AvailableBeds(api, 1))[0];

        var results = await Task.WhenAll(
            api.PostAsync("/api/admissions", new { patientId = patients[0], bedId = bed }),
            api.PostAsync("/api/admissions", new { patientId = patients[1], bedId = bed }));
        Assert.Contains(results, r => r.StatusCode == HttpStatusCode.Accepted);

        await WaitFor(async () => await BedStatus(api, bed) == "Occupied", "bed Occupied");
        await Task.Delay(3000); // give the worker time to reject the second request

        var admitted = (await api.GetAsync("/api/admissions")).EnumerateArray()
            .Where(a => a.GetProperty("bedId").GetString() == bed
                        && a.GetProperty("status").GetString() == "Admitted").ToList();
        Assert.Single(admitted);

        await Cleanup(api, admitted[0].GetProperty("id").GetString()!, bed);
    }

    static async Task<string> Admit(ApiClient api, string patient, string bed)
    {
        var res = await api.PostAsync("/api/admissions", new { patientId = patient, bedId = bed });
        Assert.Equal(HttpStatusCode.Accepted, res.StatusCode);
        var body = await res.Content.ReadFromJsonAsync<JsonElement>();
        return body.GetProperty("admissionId").GetString()!;
    }

    static async Task<string> BedStatus(ApiClient api, string bed) =>
        (await api.GetAsync($"/api/beds/{bed}")).GetProperty("status").GetString()!;

    static async Task<string> AdmissionStatus(ApiClient api, string id) =>
        (await api.GetAsync($"/api/admissions/{id}")).GetProperty("status").GetString()!;

    static async Task Cleanup(ApiClient api, string admissionId, string bed)
    {
        Assert.True((await api.PostAsync($"/api/admissions/{admissionId}/discharge")).IsSuccessStatusCode);
        await WaitFor(async () => await BedStatus(api, bed) == "Cleaning", "bed Cleaning");
        Assert.True((await api.PostAsync($"/api/beds/{bed}/clean")).IsSuccessStatusCode);
        await WaitFor(async () => await BedStatus(api, bed) == "Available", "bed Available");
    }

    static async Task WaitFor(Func<Task<bool>> condition, string what)
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (DateTime.UtcNow < deadline)
        {
            try { if (await condition()) return; } catch (HttpRequestException) { }
            await Task.Delay(500);
        }
        throw new XunitException($"Timed out waiting for: {what}");
    }
}
