using System.Text.Json;
using AlpineRecovery;
using ForgeTrust.AppSurface.Testing;

namespace ForgeTrust.AppSurface.Auth.Keycloak.Tests;

public sealed partial class AlpineResolutionTests
{
    /// <summary>
    /// Entirely synthetic owner, capture and scripted inspector. Copy the receipt to its synthetic
    /// predecessor slot to model existing history without invoking acceptance or minting an approval.
    /// </summary>
    private sealed class RecoveryFixture : IDisposable
    {
        private readonly Candidate fixture;
        internal string Root { get; }
        internal string PathOf(params string[] names) => TestPathUtils.PathUnder(Root, names);
        internal string History => PathOf("journal");
        internal string Current => PathOf("current.json");
        internal Checkpoint State { get; private set; }
        internal string StateFile => PathOf("state.json");

        /// <summary>Creates an isolated recovery journal and candidate under the test class signer.</summary>
        internal RecoveryFixture(AlpineFixture repository, string architecture = "amd64", string? root = null)
        {
            fixture = new Candidate(repository, architecture);
            Root = root ?? fixture.Path("recovery");
            Assert.False(Path.Exists(Root));
            Directory.CreateDirectory(History);
            State = new("demo", "runtime", fixture.Update.Platform, "Stable", Checkpoint.FirstUse);
            Write(StateFile, State);
            File.WriteAllBytes(Current, KeycloakCanonicalJson.Write(fixture.Trust));
        }

        internal async Task<RecoveryJob> CreateAsync(string name = "initial")
        {
            if (State.Head != Checkpoint.FirstUse)
                fixture.Replace("1.37.0-r35");
            var source = PathOf(name);
            Directory.CreateDirectory(source);
            string Input(string file) => TestPathUtils.PathUnder(source, file);
            using var preview = await Preview(fixture, State.Open(History));
            using var plan = await KeycloakSecurity.CaptureAsync(preview, fixture.Trust, Input("capture"));
            var context = await KeycloakSecurity.MaterializeAsync(plan, PathOf(name + "-original-context"));
            using var image = FinalImage(plan.Resolution!, plan.Platform.Split('/')[1], "", fixture.RuntimeLayers);
            var observed = await KeycloakSecurity.InspectCoreAsync(plan, image.InspectionImage, default, Command(image));
            await observed.WriteAsync(Input("inspection.json"));
            File.Copy(image.ArchivePath, Input("image.tar"));
            File.WriteAllBytes(Input("trust.json"), KeycloakCanonicalJson.Write(fixture.Trust));
            File.WriteAllBytes(Input("seed.json"), KeycloakCanonicalJson.Write(fixture.Seed));
            File.WriteAllBytes(Input("update.json"), fixture.Update.Write());
            File.WriteAllBytes(Input("acquisition.json"), Acquisition(fixture.State));
            Write(Input("scans.json"), new[] { new Scan("synthetic", "1", observed.Image.ManifestDigest,
                observed.Image.ConfigDigest, new string('e', 64)) });
            var pins = new Pins(new string('1', 40), new("0.0.0-test", new string('a', 64), "10.0.405", "29.0", "1.0"),
                plan.ResolutionDigest!, context.Digest, HashOf("trust.json"), HashOf("acquisition.json"),
                HashOf("inspection.json"), HashOf("scans.json"), HashOf("image.tar"), observed.Image);
            var pinsFile = PathOf(name + "-pins.json");
            Write(pinsFile, pins);
            return new("export", source, PathOf(name + "-bundle"), StateFile, History, Current, pinsFile, "Pending");

            string HashOf(string file) => KeycloakSecurity.Hash(File.ReadAllBytes(Input(file)));
        }

        internal void AddSyntheticSlot(RecoveryJob job, bool saveHead = true)
        {
            var scope = TestPathUtils.PathUnder(History, State.Scope());
            Directory.CreateDirectory(scope);
            var slot = State.Head == Checkpoint.FirstUse ? "first.json" : State.Head + ".json";
            File.Copy(TestPathUtils.PathUnder(job.Source, "capture", "resolution.json"), TestPathUtils.PathUnder(scope, slot));
            if (saveHead)
            {
                State = State with { Head = RetentionStore.Read<Pins>(job.PinsFile).Resolution };
                Write(StateFile, State);
            }
        }

        internal void WithdrawSigner() =>
            File.WriteAllBytes(Current, KeycloakCanonicalJson.Write(fixture.Trust with
            {
                WithdrawnKeys = [fixture.Update.SigningFingerprint]
            }));

        internal void RemoveUpstream()
        {
            foreach (var input in fixture.Inputs.LocalInputs)
                File.Delete(input.LocalPath);
        }

        public void Dispose() => fixture.Dispose();
    }

    private static void Write<T>(string file, T value) =>
        File.WriteAllBytes(file, JsonSerializer.SerializeToUtf8Bytes(value));
}
