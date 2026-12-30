using OpenUtau.App.Controls;

namespace OpenUtau.App.Views;

public partial class MainWindow {
    readonly MotionSurface homePage;
    readonly MotionSurface preferencesPage;
    readonly MotionSurface toolsPage;
    readonly MotionSurface overlayPage;

    // Keep home painted during transitions to settings and resources. Hiding it at
    // the start of the transition would expose the editor under the fading page.
    void SyncHomeVisibility() {
        if (shellDisposed || homePage.Motion.Leaving) return;
        bool covered = preferencesPage.Active || toolsPage.Active;
        StudioHomeHost.IsVisible = Home != null &&
            (!covered || preferencesPage.Entering || toolsPage.Entering);
        StudioHomeHost.IsHitTestVisible = !covered && Home != null;
    }

    void FinishPageMotion() {
        preferencesPage.Motion.Finish();
        toolsPage.Motion.Finish();
        homePage.Motion.Finish();
        overlayPage.Motion.Finish();
    }
}
