# Changelog

## [0.2.0](https://github.com/shoji-labs/wosh/compare/v0.1.0...v0.2.0) (2026-12-30)


### Features

* add mosh-server setup, which opens the firewall and checks the rest ([#3](https://github.com/shoji-labs/wosh/issues/3)) ([5344056](https://github.com/shoji-labs/wosh/commit/5344056574aac218bec4e17d08eb17afb843af92))


### Performance Improvements

* send only what changed on the screen, without allocating ([#5](https://github.com/shoji-labs/wosh/issues/5)) ([6ea40b7](https://github.com/shoji-labs/wosh/commit/6ea40b779b6991ae578483a35bbfd0dbe66a9c88))
* show typed keys sooner and send less than mosh does ([#6](https://github.com/shoji-labs/wosh/issues/6)) ([d26ebb0](https://github.com/shoji-labs/wosh/commit/d26ebb0e0c86116f5b3e7f6a78f1e11baece05f8))
* show typed keys sooner on a weak mobile connection ([#7](https://github.com/shoji-labs/wosh/issues/7)) ([8419165](https://github.com/shoji-labs/wosh/commit/84191657d7877640fb54b229afba1c1e7893fbae))

## 0.1.0 (2026-12-24)


### Features

* serve a shell to a standard mosh client on Windows ([113db3f](https://github.com/shoji-labs/wosh/commit/113db3fecff4fe5fb8b0d023607b9c167da34e7f))


### Bug Fixes

* give the shell the PATH of a normal login when started through sh ([37ab015](https://github.com/shoji-labs/wosh/commit/37ab015a29bc0d236cb9703015947fb8f54dd67b))
