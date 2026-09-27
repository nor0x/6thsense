import SwiftUI

@main
struct SixthSenseApp: App {
    @StateObject private var model = AppModel()

    var body: some Scene {
        MenuBarExtra("SixthSense", systemImage: "eye.circle") {
            Text(model.status)
            Divider()
            Button("Open SixthSense Folder") { Task { await model.openFolder() } }
            Button("Open Web App") { model.openWebApp() }
            Button(model.paused ? "Resume Syncing" : "Pause Syncing") { Task { await model.togglePause() } }
            SettingsLink { Text("Settings…") }
            Divider()
            Button("Quit SixthSense") { model.quit() }.keyboardShortcut("q")
        }

        Settings {
            SettingsView(model: model)
        }
    }
}

struct SettingsView: View {
    @ObservedObject var model: AppModel

    var body: some View {
        Form {
            Picker("Sync with", selection: $model.mode) {
                Text("This Mac (a knowledge file)").tag(BackendMode.local)
                Text("A SixthSense server").tag(BackendMode.remote)
            }
            .pickerStyle(.radioGroup)

            if model.mode == .local {
                TextField("Knowledge file", text: $model.knowledgeFile)
            } else {
                TextField("Server", text: $model.serverURL)
                HStack {
                    Text(model.signedIn ? "Signed in." : "Not signed in.").foregroundStyle(.secondary)
                    Spacer()
                    if model.signedIn {
                        Button("Sign Out") { Task { await model.signOut() } }
                    } else {
                        Button("Sign In…") { Task { await model.signIn() } }
                    }
                }
            }

            HStack {
                Spacer()
                Button("Apply") { Task { await model.restart() } }.keyboardShortcut(.defaultAction)
            }
        }
        .padding(20)
        .frame(width: 460)
    }
}
