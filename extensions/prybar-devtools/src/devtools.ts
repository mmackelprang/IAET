// DevTools entry point: registers the Prybar panel in Chrome DevTools

chrome.devtools.panels.create(
  "Prybar",
  "/icons/icon16.png",
  "/panel.html",
  (_panel) => {
    // Panel registered; panel.ts handles the rest
  }
);
