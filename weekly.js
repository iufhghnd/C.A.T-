(function () {
    var countText = document.getElementById("bulletin-count");
    var stage = document.getElementById("bulletin-stage");
    var bulletins = window.CAT_WEEKLY_BULLETINS;
    var count = 0;
    var current = 0;
    var lightbox = document.getElementById("bulletin-lightbox");
    var largeImage = document.getElementById("bulletin-large-image");
    var detailText = document.getElementById("bulletin-detail-text");
    var previous = document.getElementById("bulletin-previous");
    var next = document.getElementById("bulletin-next");

    function isValidBulletin(bulletin) {
        return bulletin &&
            typeof bulletin.image === "string" &&
            /^weekly-images\/[A-Za-z0-9._-]+\.(?:png|jpe?g|gif)$/i.test(bulletin.image) &&
            bulletin.image.indexOf("..") === -1 &&
            typeof bulletin.description === "string";
    }

    function createBulletinSlides() {
        if (!bulletins || typeof bulletins.length !== "number") {
            return false;
        }

        var index;
        for (index = 0; index < bulletins.length && index < 7; index++) {
            if (!isValidBulletin(bulletins[index])) {
                return false;
            }
        }

        count = Math.min(bulletins.length, 7);
        for (index = 0; index < count; index++) {
            var bulletin = bulletins[index];
            var slide = document.createElement("div");
            var imageButton = document.createElement("button");
            var image = document.createElement("img");

            slide.id = "bulletin-slide-" + index;
            slide.className = index === 0
                ? "bulletin-slide bulletin-slide-active"
                : "bulletin-slide";
            imageButton.type = "button";
            imageButton.className = "bulletin-image-button";
            imageButton.id = "bulletin-open-" + index;
            imageButton.title = "点击放大并查看报刊描述";
            image.src = bulletin.image;
            image.alt = "第 " + (index + 1) + " 期每周报刊";
            imageButton.appendChild(image);
            slide.appendChild(imageButton);
            stage.appendChild(slide);
        }

        return true;
    }

    function bind(element, eventName, handler) {
        if (element.addEventListener) {
            element.addEventListener(eventName, handler, false);
        } else if (element.attachEvent) {
            element.attachEvent("on" + eventName, handler);
        }
    }

    function getEvent(eventObject) {
        return eventObject || window.event;
    }

    function getTarget(eventObject) {
        return eventObject.target || eventObject.srcElement;
    }

    function stopEvent(eventObject) {
        if (eventObject.preventDefault) {
            eventObject.preventDefault();
        }
        eventObject.returnValue = false;
        return false;
    }

    function updateCounter() {
        if (count === 0) {
            countText.innerHTML = "0 / 0";
        } else {
            countText.innerHTML = (current + 1) + " / " + count;
        }
    }

    function showSlide(index) {
        if (count === 0) {
            return;
        }
        current = (index + count) % count;
        for (var i = 0; i < count; i++) {
            var slide = document.getElementById("bulletin-slide-" + i);
            slide.className = i === current
                ? "bulletin-slide bulletin-slide-active"
                : "bulletin-slide";
        }
        updateCounter();
        if (lightbox.className.indexOf("bulletin-lightbox-open") !== -1) {
            openLightbox();
        }
    }

    function openLightbox() {
        var image = document.getElementById("bulletin-open-" + current).getElementsByTagName("img")[0];
        largeImage.src = image.src;
        detailText.innerHTML = "";
        detailText.appendChild(document.createTextNode(bulletins[current].description));
        lightbox.className = "bulletin-lightbox bulletin-lightbox-open";
    }

    function closeLightbox() {
        lightbox.className = "bulletin-lightbox";
    }

    function changeSlide(amount) {
        if (count > 0) {
            showSlide(current + amount);
        }
    }

    bind(previous, "click", function (eventObject) {
        changeSlide(-1);
        return stopEvent(getEvent(eventObject));
    });

    bind(next, "click", function (eventObject) {
        changeSlide(1);
        return stopEvent(getEvent(eventObject));
    });

    bind(document.getElementById("bulletin-close"), "click", function (eventObject) {
        closeLightbox();
        return stopEvent(getEvent(eventObject));
    });

    bind(lightbox, "click", function (eventObject) {
        var event = getEvent(eventObject);
        if (getTarget(event) === lightbox) {
            closeLightbox();
        }
    });

    if (!createBulletinSlides()) {
        document.getElementById("bulletin-empty").innerHTML = "报刊数据格式错误，请联系网站维护者。";
        previous.disabled = true;
        next.disabled = true;
        return;
    }

    if (count === 0) {
        document.getElementById("bulletin-empty").innerHTML = "本周报刊暂未发布。";
    } else {
        document.getElementById("bulletin-empty").className = "bulletin-empty bulletin-empty-hidden";
    }

    for (var index = 0; index < count; index++) {
        (function (slideIndex) {
            bind(document.getElementById("bulletin-open-" + slideIndex), "click", function (eventObject) {
                showSlide(slideIndex);
                openLightbox();
                return stopEvent(getEvent(eventObject));
            });
        }(index));
    }

    bind(document, "keydown", function (eventObject) {
        var event = getEvent(eventObject);
        var target = getTarget(event);
        var tagName = target && target.tagName ? target.tagName.toLowerCase() : "";
        if (tagName === "input" || tagName === "textarea" || tagName === "select") {
            return true;
        }

        if (event.keyCode === 37) {
            changeSlide(-1);
            return stopEvent(event);
        }
        if (event.keyCode === 39) {
            changeSlide(1);
            return stopEvent(event);
        }
        if (event.keyCode === 27 && lightbox.className.indexOf("bulletin-lightbox-open") !== -1) {
            closeLightbox();
            return stopEvent(event);
        }
        return true;
    });

    previous.disabled = count < 2;
    next.disabled = count < 2;
    updateCounter();
}());
